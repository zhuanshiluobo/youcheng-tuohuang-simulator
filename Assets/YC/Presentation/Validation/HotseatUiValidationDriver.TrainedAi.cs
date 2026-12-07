#if UNITY_EDITOR || DEVELOPMENT_BUILD
using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using UnityEngine;
using UnityEngine.UI;
using YC.AI.Adapters;
using YC.AI.Config;
using YC.AI.Contracts;
using YC.AI.Execution;
using YC.AI.Ledger;
using YC.AI.Observation;
using YC.AI.Policies;
using YC.AI.Strategic;
using YC.AI.Tactical;
using YC.AI.Valuation;
using YC.Application.Gameplay;
using YC.Application.Interactions;
using YC.Domain.Cards;
using YC.Domain.Commands;
using YC.Domain.Effects;
using YC.Domain.Facilities;
using YC.Domain.Influence;
using YC.Domain.Interactions;
using YC.Domain.Items;
using YC.Domain.Maps;
using YC.Domain.Presentation;
using YC.Domain.Rules;
using YC.Domain.State;
using YC.Domain.Travel;
using YC.PlayerJourney;
using YC.Presentation.Workflows;

namespace YC.Presentation.Validation
{
    public sealed partial class HotseatUiValidationDriver
    {
        private sealed class TrainedAiSeatState
        {
            public string GameId;
            public int PlayerId;
            public TacticalDecisionService Policy;
            public BotCandidateAdapter CandidateAdapter;
            public StrategicContextService StrategicService;
            public InteractionLedgerService LedgerService;
            public StrategicContext StrategicContext;
            public InteractionLedger Ledger;
            public CurrentOperationIntent Intent;
            public System.Random Random;
            public readonly RandomBaselinePolicy FallbackPolicy = new RandomBaselinePolicy();
            public string LastAttemptScopeKey;
            public readonly HashSet<string> FailedCandidateIds = new HashSet<string>(StringComparer.Ordinal);
        }

        private readonly Dictionary<string, TrainedAiSeatState> trainedAiSeats = new Dictionary<string, TrainedAiSeatState>(StringComparer.Ordinal);
        private string trainedAiPlannedMoveTarget;
        private string trainedAiPlannedBuildFacilityId;
        private string trainedAiPlannedBuildPaymentMode;
        private int trainedAiPlannedBuildSlot = -1;
        private string trainedAiPlannedExploreTarget;
        private List<string> trainedAiPlannedExploreRoutes;
        private Dictionary<string, string> trainedAiPlannedExploreRecipients;
        private string trainedAiPlannedDeclareStyleId;
        private int[] trainedAiPlannedDeclareSlots;
        private string trainedAiPlannedSpecialActionId;
        private string trainedAiPlannedSpecialMarkerId;

        private bool UseTrainedAiPolicy =>
            CampaignMode &&
            !UiRegressionMode &&
            !LuaApiAcceptanceMode &&
            !string.Equals(Argument("--yc-ui-driver-policy="), "legacy", StringComparison.OrdinalIgnoreCase);

        private void ClearTrainedAiPlans()
        {
            trainedAiPlannedMoveTarget = null;
            trainedAiPlannedBuildFacilityId = null;
            trainedAiPlannedBuildPaymentMode = null;
            trainedAiPlannedBuildSlot = -1;
            trainedAiPlannedExploreTarget = null;
            trainedAiPlannedExploreRoutes = null;
            trainedAiPlannedExploreRecipients = null;
            trainedAiPlannedDeclareStyleId = null;
            trainedAiPlannedDeclareSlots = null;
            trainedAiPlannedSpecialActionId = null;
            trainedAiPlannedSpecialMarkerId = null;
        }

        private TrainedAiSeatState GetTrainedAiSeat(GameStateView visible, int playerId)
        {
            string gameId = visible?.GameId ?? State?.GameId ?? string.Empty;
            string key = gameId + ":" + playerId.ToString(CultureInfo.InvariantCulture);
            if (trainedAiSeats.TryGetValue(key, out var existing)) return existing;

            var mapQuery = Read(mobile, "mapQuery") as IMapQueryService ??
                           new MapQueryService(StaticMapDefinitions.Resolve(State?.MapId ?? visible?.MapId));
            var publicDefinitions = Read(mobile, "sessionPublicDefinitions") as GameContentDefinitions ??
                                    State?.ContentDefinitions ?? new GameContentDefinitions();
            var textCatalog = Read(mobile, "sessionTextCatalog") as IGameplayTextCatalog;
            var registry = Read(mobile, "effectRegistry") as EffectRegistry;

            var bundle = BotDifficultyCatalog.CreateBundle(
                BotDifficultyId.Hard,
                BotRelationStyleId.Balanced,
                BotRouteStrategyId.Auto);
            var policy = new TacticalDecisionService(
                mapQuery,
                bundle.ValueProfile,
                bundle.ScoringOptions,
                "trained_ui_hard_balanced_auto");
            var seat = new TrainedAiSeatState
            {
                GameId = gameId,
                PlayerId = playerId,
                Policy = policy,
                CandidateAdapter = new BotCandidateAdapter(mapQuery, publicDefinitions, textCatalog, registry),
                StrategicService = new StrategicContextService(mapQuery, policy.ValueProfile),
                LedgerService = new InteractionLedgerService(),
                StrategicContext = new StrategicContext { SeatPlayerId = playerId },
                Ledger = new InteractionLedger { GameId = gameId, ObserverPlayerId = playerId },
                Intent = new CurrentOperationIntent(),
                Random = new System.Random(ComputeTrainedAiSeed(key))
            };
            trainedAiSeats[key] = seat;
            return seat;
        }

        private static int ComputeTrainedAiSeed(string key)
        {
            unchecked
            {
                uint hash = 2166136261;
                if (!string.IsNullOrEmpty(key))
                {
                    for (var i = 0; i < key.Length; i++)
                    {
                        hash ^= key[i];
                        hash *= 16777619;
                    }
                }
                return (int)(hash & 0x7FFFFFFF);
            }
        }

        private bool TryTrainedAiDecide(
            bool allowOptionalInsertions,
            out BotCandidate selected,
            out ScoreBreakdown breakdown,
            Func<BotCandidate, bool> filter = null,
            string contextTag = null)
        {
            selected = null;
            breakdown = null;
            if (!UseTrainedAiPolicy) return false;
            var visible = CurrentPaymentView();
            if (visible == null || visible.ViewerRole != GameStateViewerRole.Player || visible.ViewerPlayerId != LocalPlayer)
                return false;

            var seat = GetTrainedAiSeat(visible, LocalPlayer);
            string scopeKey = $"{visible.GameId}:{visible.Round}:{(int)visible.Phase}:{visible.ActionRound}:{visible.StateRevision}:{Request?.InteractionId ?? ""}";
            if (!string.Equals(seat.LastAttemptScopeKey, scopeKey, StringComparison.Ordinal))
            {
                seat.LastAttemptScopeKey = scopeKey;
                seat.FailedCandidateIds.Clear();
            }

            var observation = BotObservationBuilder.Build(visible, LocalPlayer);
            seat.LedgerService.SyncFromView(seat.Ledger, visible, seat.Policy.ValueProfile);
            if (seat.Policy.Options.EnableStrategicBonus)
                seat.StrategicService.UpdateIfNeeded(seat.StrategicContext, observation);

            List<BotCandidate> candidates;
            try
            {
                candidates = seat.CandidateAdapter.EnumerateCandidates(
                    observation,
                    seat.Intent,
                    allowOptionalInsertions,
                    seat.Policy.ValueProfile,
                    seat.StrategicContext);
            }
            catch (Exception ex)
            {
                Append("训练人机决策.jsonl", new
                {
                    visible.GameId, visible.Round, visible.ActionRound, Phase = visible.Phase.ToString(),
                    PlayerId = LocalPlayer, Context = contextTag ?? Request?.InteractionTypeId ?? "action",
                    Error = "enumerate_exception:" + ex.Message, Fallback = true
                });
                return false;
            }

            if (candidates == null || candidates.Count == 0) return false;

            var selectable = candidates.Where(c =>
                c != null &&
                !seat.FailedCandidateIds.Contains(c.CandidateId) &&
                (filter == null || filter(c))).ToList();
            if (selectable.Count == 0) return false;

            BotDecision decision = null;
            try
            {
                decision = seat.Policy.SelectDecision(
                    observation,
                    selectable,
                    seat.StrategicContext,
                    seat.Ledger,
                    seat.Intent,
                    seat.Random);
            }
            catch (Exception ex)
            {
                Append("训练人机决策.jsonl", new
                {
                    visible.GameId, visible.Round, visible.ActionRound, Phase = visible.Phase.ToString(),
                    PlayerId = LocalPlayer, Context = contextTag ?? Request?.InteractionTypeId ?? "action",
                    Error = "policy_exception:" + ex.Message, Fallback = true
                });
                decision = null;
            }

            if (decision != null)
            {
                selected = selectable.FirstOrDefault(c => c.CandidateId == decision.SelectedCandidateId);
                breakdown = decision.Breakdown;
            }
            if (selected == null)
            {
                var fb = seat.FallbackPolicy.SelectDecision(
                    observation,
                    selectable,
                    seat.StrategicContext,
                    seat.Ledger,
                    seat.Intent,
                    seat.Random);
                selected = selectable.FirstOrDefault(c => c.CandidateId == fb?.SelectedCandidateId) ?? selectable[0];
            }

            Append("训练人机决策.jsonl", new
            {
                visible.GameId,
                visible.Round,
                visible.ActionRound,
                Phase = visible.Phase.ToString(),
                PlayerId = LocalPlayer,
                Revision = visible.StateRevision,
                Context = contextTag ?? Request?.InteractionTypeId ?? "action",
                PolicyId = seat.Policy.PolicyId,
                RouteStance = seat.StrategicContext?.RouteStance.ToString(),
                CandidateCount = selectable.Count,
                SelectedCandidateId = selected.CandidateId,
                selected.Category,
                CommandKind = selected.CommandKind.ToString(),
                selected.SourceId,
                selected.TargetId,
                OptionIds = selected.Command?.OptionIds ?? selected.OptionIds,
                FinalScore = breakdown?.FinalScore
            });
            return true;
        }

        private void MarkTrainedAiCandidateFailed(BotCandidate candidate, string reason)
        {
            if (candidate == null) return;
            var visible = CurrentPaymentView();
            if (visible == null) return;
            var seat = GetTrainedAiSeat(visible, LocalPlayer);
            seat.FailedCandidateIds.Add(candidate.CandidateId);
            Append("训练人机决策.jsonl", new
            {
                visible.GameId, visible.Round, visible.ActionRound, Phase = visible.Phase.ToString(),
                PlayerId = LocalPlayer, Revision = visible.StateRevision,
                SkippedCandidateId = candidate.CandidateId, CommandKind = candidate.CommandKind.ToString(),
                Reason = reason
            });
        }

        private bool TryTrainedAiRequestOptions(
            InteractionRequestProjection request,
            out List<string> optionIds,
            out BotCandidate chosen,
            Func<BotCandidate, bool> filter = null)
        {
            optionIds = null;
            chosen = null;
            if (!UseTrainedAiPolicy || request == null) return false;
            if (!TryTrainedAiDecide(
                    allowOptionalInsertions: false,
                    out chosen,
                    out _,
                    c => c.CommandKind == GameCommandKind.AnswerInteraction &&
                         (string.IsNullOrEmpty(c.RequestId) || c.RequestId == request.InteractionId) &&
                         (filter == null || filter(c)),
                    "request:" + request.InteractionTypeId))
            {
                return false;
            }
            var raw = chosen.Command?.OptionIds != null && chosen.Command.OptionIds.Count > 0
                ? chosen.Command.OptionIds
                : chosen.OptionIds;
            optionIds = raw == null ? new List<string>() : new List<string>(raw);
            return true;
        }

        private bool TryTrainedAiCleanupOption(out string optionId, out bool preferEndAction)
        {
            optionId = null;
            preferEndAction = false;
            if (!UseTrainedAiPolicy) return false;
            if (!TryTrainedAiDecide(
                    allowOptionalInsertions: true,
                    out var chosen,
                    out _,
                    c => c.CommandKind == GameCommandKind.InvokeSettlementOption || c.CommandKind == GameCommandKind.EndAction,
                    "cleanup"))
            {
                return false;
            }
            if (chosen.CommandKind == GameCommandKind.EndAction)
            {
                preferEndAction = true;
                return true;
            }
            if (chosen.Command?.Parameters != null &&
                chosen.Command.Parameters.TryGetValue("optionId", out var opt) &&
                !string.IsNullOrEmpty(opt))
            {
                optionId = opt;
                return true;
            }
            return false;
        }

        private bool TryTrainedAiHarvestPlan(
            RouteSelectionSession session,
            RouteSelectionRequestBinding binding,
            out HashSet<string> desiredLocations,
            out List<RouteRecipientChoice> desiredRoutes)
        {
            desiredLocations = null;
            desiredRoutes = null;
            if (!UseTrainedAiPolicy || session == null || binding == null || Request == null) return false;
            if (!TryTrainedAiRequestOptions(
                    Request,
                    out var optionIds,
                    out _,
                    c => c.Category != "route_select.cancel"))
            {
                return false;
            }

            var locs = new HashSet<string>(StringComparer.Ordinal);
            var routes = new List<RouteRecipientChoice>();
            var seenRoutes = new HashSet<string>(StringComparer.Ordinal);
            foreach (var raw in optionIds)
            {
                if (!TryDecodeRouteSelectionOption(raw, binding.ScopeKey, out bool isLocation, out string targetId, out string recipientKey))
                    continue;
                if (isLocation && !string.IsNullOrEmpty(targetId))
                    locs.Add(targetId);
                else if (!isLocation && !string.IsNullOrEmpty(targetId) && seenRoutes.Add(targetId))
                    routes.Add(new RouteRecipientChoice(targetId, recipientKey ?? string.Empty));
            }
            desiredLocations = locs;
            desiredRoutes = routes;
            return true;
        }

        private static bool TryDecodeRouteSelectionOption(
            string raw,
            string scopeKey,
            out bool isLocation,
            out string targetId,
            out string recipientKey)
        {
            isLocation = false;
            targetId = null;
            recipientKey = null;
            if (string.IsNullOrEmpty(raw)) return false;
            var parts = raw.Split('.');
            if (parts.Length < 4 || parts[0] != "rs1" || parts[1] != scopeKey) return false;
            if (parts.Length == 4 && parts[2] == "location" && TryDecodeBase64Url(parts[3], out targetId))
            {
                isLocation = true;
                return true;
            }
            if (parts.Length == 5 && parts[2] == "route" &&
                TryDecodeBase64Url(parts[3], out targetId) &&
                TryDecodeBase64Url(parts[4], out recipientKey))
            {
                isLocation = false;
                return true;
            }
            return false;
        }

        private static bool TryDecodeBase64Url(string encoded, out string decoded)
        {
            decoded = string.Empty;
            if (string.IsNullOrEmpty(encoded)) return false;
            try
            {
                string padded = encoded.Replace('-', '+').Replace('_', '/');
                int mod = padded.Length % 4;
                if (mod > 0) padded += new string('=', 4 - mod);
                decoded = System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(padded));
                return true;
            }
            catch (FormatException)
            {
                return false;
            }
        }

        private bool TryTrainedAiSalePlan(
            InteractionRequestProjection request,
            out int[] sellAmounts,
            out bool preferFinish)
        {
            sellAmounts = null;
            preferFinish = false;
            if (!UseTrainedAiPolicy || request == null) return false;
            if (!TryTrainedAiRequestOptions(request, out var optionIds, out var chosen))
                return false;
            if (chosen.EffectSummary?.IsDeclineOrEnd == true ||
                optionIds.Count == 0 ||
                optionIds.Any(id => string.Equals(id, "finish", StringComparison.OrdinalIgnoreCase) ||
                                    string.Equals(id, "decline", StringComparison.OrdinalIgnoreCase) ||
                                    string.Equals(id, "done", StringComparison.OrdinalIgnoreCase)))
            {
                preferFinish = true;
                return true;
            }

            var amounts = new int[4];
            bool parsedAny = false;
            foreach (var id in optionIds)
            {
                if (string.IsNullOrEmpty(id)) continue;
                var parts = id.Split('|');
                if (parts.Length >= 5 && (parts[0] == "sell" || parts[0] == "pay"))
                {
                    for (int i = 0; i < 4; i++)
                    {
                        if (int.TryParse(parts[i + 1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int v) && v > 0)
                        {
                            amounts[i] += v;
                            parsedAny = true;
                        }
                    }
                }
                else
                {
                    int idx = id.IndexOf("originium_shard", StringComparison.OrdinalIgnoreCase) >= 0 || id.IndexOf("originium-shard", StringComparison.OrdinalIgnoreCase) >= 0 ? 1 :
                              id.IndexOf("pure_originium", StringComparison.OrdinalIgnoreCase) >= 0 || id.IndexOf("pure-originium", StringComparison.OrdinalIgnoreCase) >= 0 ? 3 :
                              id.IndexOf("iron", StringComparison.OrdinalIgnoreCase) >= 0 ? 2 :
                              id.IndexOf("originium", StringComparison.OrdinalIgnoreCase) >= 0 ? 0 : -1;
                    if (idx >= 0)
                    {
                        amounts[idx]++;
                        parsedAny = true;
                    }
                }
            }
            if (!parsedAny) return false;
            sellAmounts = amounts;
            return true;
        }

        private IEnumerator TrainedAiCampaignAction()
        {
            int actor = LocalPlayer;
            for (int attempt = 0; attempt < 24; attempt++)
            {
                if (Request != null || Route?.IsActive == true || preparedMainAction != null) yield break;
                if (!TryTrainedAiDecide(true, out var chosen, out _, null, "main_action"))
                    break;

                bool executed = false;
                if (chosen.CommandKind == GameCommandKind.EndAction)
                {
                    if (mobile.CanEndCurrentAction())
                    {
                        yield return PressEndAction("训练人机结束当前行动");
                        yield break;
                    }
                    MarkTrainedAiCandidateFailed(chosen, "end_button_unavailable");
                    continue;
                }

                if (chosen.CommandKind == GameCommandKind.InvokeSettlementOption &&
                    chosen.Command?.Parameters != null &&
                    chosen.Command.Parameters.TryGetValue("intent", out var intent) &&
                    intent == AbilityActionCommand.Intent &&
                    chosen.Command.Parameters.TryGetValue("optionId", out var optionId))
                {
                    yield return TryExecuteTrainedAiAbilityAction(chosen, optionId, ok => executed = ok);
                    if (executed) yield break;
                    MarkTrainedAiCandidateFailed(chosen, "ability_action_button_unavailable");
                    continue;
                }

                if (chosen.CommandKind == GameCommandKind.UseCharacterCard &&
                    chosen.Command?.Parameters != null &&
                    chosen.Command.Parameters.TryGetValue("cardId", out var cardId))
                {
                    yield return Press(MarkedButton("action.tab.1"), "训练人机切至快速行动页签");
                    var marker = FindObjectsOfType<PlayerAutomationId>()
                        .FirstOrDefault(v => v.Id == "action.character." + cardId);
                    var btn = marker?.GetComponent<Button>();
                    if (btn != null && btn.IsActive() && btn.IsInteractable())
                    {
                        yield return Press(btn, "训练人机使用角色牌" + cardId);
                        yield break;
                    }
                    MarkTrainedAiCandidateFailed(chosen, "character_button_unavailable");
                    continue;
                }

                if (chosen.CommandKind == GameCommandKind.DeclareCityStyle)
                {
                    yield return Press(MarkedButton("action.tab.2"), "训练人机切至城市样式页签");
                    var declButton = hud.ActionPanelView.DeclareCityStyleButton;
                    var declPanel = (Read(mobile, "turnActionPresenter") as TurnActionPresenter)?.BuildActionPanelViewModel();
                    if (declPanel?.CanDeclareCityStyle == true && declButton != null && declButton.IsActive() && declButton.IsInteractable())
                    {
                        trainedAiPlannedDeclareStyleId = chosen.Command?.Parameters != null &&
                            chosen.Command.Parameters.TryGetValue("cityStyleId", out var sid) ? sid : chosen.TargetId;
                        trainedAiPlannedDeclareSlots = null;
                        if (chosen.Command?.Parameters != null &&
                            chosen.Command.Parameters.TryGetValue("usedCityBoardSlotIndexes", out var slotsRaw) &&
                            !string.IsNullOrWhiteSpace(slotsRaw))
                        {
                            trainedAiPlannedDeclareSlots = slotsRaw.Split(',')
                                .Select(s => int.TryParse(s.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int v) ? v : -1)
                                .Where(v => v >= 0).ToArray();
                        }
                        yield return Press(declButton, "训练人机打开城市样式宣告入口");
                        yield return CampaignDeclareStyle();
                        trainedAiPlannedDeclareStyleId = null;
                        trainedAiPlannedDeclareSlots = null;
                        yield break;
                    }
                    MarkTrainedAiCandidateFailed(chosen, "declare_style_unavailable");
                    continue;
                }

                if (chosen.CommandKind == GameCommandKind.UseSpecialAction)
                {
                    yield return Press(MarkedButton("action.tab.0"), "训练人机切至主要行动页签");
                    var spOptions = (Read(mobile, "turnActionPresenter") as TurnActionPresenter)?.CityStyleInteraction.QuerySpecialActions().Options;
                    if (hud.ActionPanelView.SpecialButton != null &&
                        hud.ActionPanelView.SpecialButton.IsActive() &&
                        hud.ActionPanelView.SpecialButton.IsInteractable() &&
                        spOptions?.Any(o => o.CanUse) == true)
                    {
                        trainedAiPlannedSpecialActionId = chosen.Command?.Parameters != null &&
                            chosen.Command.Parameters.TryGetValue("specialActionId", out var spId) ? spId : chosen.SourceId;
                        trainedAiPlannedSpecialMarkerId = chosen.Command?.Parameters != null &&
                            chosen.Command.Parameters.TryGetValue("declarationMarkerId", out var mkId) ? mkId : null;
                        yield return Press(hud.ActionPanelView.SpecialButton, "训练人机打开特殊行动入口");
                        int before = commands.Count, rev = State.EffectRuntime.StateRevision;
                        yield return NormalChoice();
                        trainedAiPlannedSpecialActionId = null;
                        trainedAiPlannedSpecialMarkerId = null;
                        if (commands.Count > before || State.EffectRuntime.StateRevision > rev || Request != null)
                            yield break;
                    }
                    MarkTrainedAiCandidateFailed(chosen, "special_action_unavailable");
                    continue;
                }

                if (chosen.CommandKind == GameCommandKind.BuildFacility)
                {
                    yield return Press(MarkedButton("action.tab.0"), "训练人机切至主要行动页签");
                    string facilityId = chosen.Command?.Parameters != null &&
                        chosen.Command.Parameters.TryGetValue("facilityId", out var fid) ? fid : chosen.SourceId;
                    string payMode = chosen.Command?.Parameters != null &&
                        chosen.Command.Parameters.TryGetValue(BuildFacilityCommandHandler.PaymentModeParameter, out var pm) ? pm : null;
                    int slotIdx = chosen.Command?.Parameters != null &&
                        chosen.Command.Parameters.TryGetValue("cityBoardSlotIndex", out var sStr) &&
                        int.TryParse(sStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsedSlot) ? parsedSlot : -1;

                    string buildWindow = State.Round + ":" + State.ActionRound + ":" + actor + ":";
                    var options = CurrentRegisteredBuildOptions().Query(State, actor);
                    var match = options.FirstOrDefault(o =>
                        o.FacilityId == facilityId &&
                        BuildFacilitySelectionController.CanPrepareOption(o) &&
                        o.PaymentOptions.Any(p => p.IsAvailable) &&
                        o.SlotOptions.Any(s => s.IsLegal) &&
                        !attemptedBuildPreparations.Contains(buildWindow + o.FacilityId));

                    if (match != null && hud.ActionPanelView.BuildButton != null && hud.ActionPanelView.BuildButton.IsInteractable())
                    {
                        trainedAiPlannedBuildFacilityId = match.FacilityId;
                        trainedAiPlannedBuildPaymentMode = payMode;
                        trainedAiPlannedBuildSlot = slotIdx;
                        attemptedBuildPreparations.Add(buildWindow + match.FacilityId);
                        lastBuildItem = match.FacilityId;
                        lastBuildDefinition = match.DefinitionId;
                        lastBuildRecorded = false;
                        yield return Press(hud.ActionPanelView.BuildButton, "训练人机进入建设供应区");
                        preparedMainAction = new PreparedMainActionContinuation
                        {
                            GameId = State.GameId,
                            Kind = "build",
                            TargetId = match.FacilityId,
                            PlayerId = actor,
                            Round = State.Round,
                            ActionRound = State.ActionRound
                        };
                        int before = commands.Count;
                        yield return Press(CurrentBuildButton("build.candidate." + match.FacilityId), "训练人机选择设施" + match.DefinitionId);
                        Require(!commands.Skip(before).Any(record => (Read(record, "Command") as GameCommand)?.Kind == GameCommandKind.BuildFacility),
                            "仅选择设施准备费用，不应已经提交最终建设");
                        RecordVisiblePaymentSummary();
                        yield break;
                    }
                    MarkTrainedAiCandidateFailed(chosen, "build_facility_unavailable");
                    continue;
                }

                if (chosen.CommandKind == GameCommandKind.MoveCity)
                {
                    yield return Press(MarkedButton("action.tab.0"), "训练人机切至主要行动页签");
                    if (hud.ActionPanelView.MoveCityButton != null && hud.ActionPanelView.MoveCityButton.IsInteractable())
                    {
                        trainedAiPlannedMoveTarget = chosen.TargetId;
                        yield return BeginCampaignMove();
                        yield break;
                    }
                    MarkTrainedAiCandidateFailed(chosen, "move_city_button_unavailable");
                    continue;
                }

                if (chosen.CommandKind == GameCommandKind.ExploreLocation)
                {
                    yield return Press(MarkedButton("action.tab.0"), "训练人机切至主要行动页签");
                    if (hud.ActionPanelView.ExploreButton != null && hud.ActionPanelView.ExploreButton.IsInteractable())
                    {
                        trainedAiPlannedExploreTarget = chosen.TargetId;
                        trainedAiPlannedExploreRoutes = null;
                        trainedAiPlannedExploreRecipients = null;
                        if (chosen.Command?.Parameters != null &&
                            chosen.Command.Parameters.TryGetValue(ExploreLocationCommandHandler.RouteIdsParameter, out var routeStr) &&
                            !string.IsNullOrWhiteSpace(routeStr))
                        {
                            trainedAiPlannedExploreRoutes = routeStr.Split(',')
                                .Select(s => s.Trim()).Where(s => !string.IsNullOrEmpty(s)).ToList();
                        }
                        if (chosen.Command?.Parameters != null &&
                            chosen.Command.Parameters.TryGetValue(ExploreLocationCommandHandler.PaymentRecipientsParameter, out var recStr) &&
                            !string.IsNullOrWhiteSpace(recStr))
                        {
                            trainedAiPlannedExploreRecipients = new Dictionary<string, string>(StringComparer.Ordinal);
                            foreach (var pair in recStr.Split(';'))
                            {
                                var kv = pair.Split('=');
                                if (kv.Length == 2 && !string.IsNullOrWhiteSpace(kv[0]))
                                    trainedAiPlannedExploreRecipients[kv[0].Trim()] = kv[1].Trim();
                            }
                        }
                        yield return Press(hud.ActionPanelView.ExploreButton, "训练人机进入地图探索");
                        if (Route?.IsActive == true) yield break;
                    }
                    MarkTrainedAiCandidateFailed(chosen, "explore_button_unavailable");
                    continue;
                }

                if (chosen.CommandKind == GameCommandKind.DeployInfluence)
                {
                    yield return Press(MarkedButton("action.tab.0"), "训练人机切至主要行动页签");
                    if (!ActionUnavailableThisWindow(GameCommandKind.DeployInfluence, actor) &&
                        hud.ActionPanelView.DeployButton != null &&
                        hud.ActionPanelView.DeployButton.IsInteractable() &&
                        !string.IsNullOrEmpty(chosen.TargetId))
                    {
                        var observed = BeginObservedAction(GameCommandKind.DeployInfluence, actor, "", chosen.TargetId, "action:deploy");
                        yield return Press(hud.ActionPanelView.DeployButton, "训练人机进入部署影响力");
                        var mapTarget = FindObjectsOfType<MapButtonView>().FirstOrDefault(b =>
                            b.TargetKind == WorkflowHighlightTargetKind.InfluenceSlot &&
                            b.TargetId == chosen.TargetId &&
                            b.IsInteractive);
                        if (mapTarget != null)
                        {
                            int deployCommandsBefore = commands.Count;
                            yield return MapPress(WorkflowHighlightTargetKind.InfluenceSlot, chosen.TargetId, "训练人机部署选择");
                            if (commands.Count == deployCommandsBefore)
                                yield return MapPress(WorkflowHighlightTargetKind.InfluenceSlot, chosen.TargetId, "训练人机部署确认");
                            yield return ResolveObservedInfluenceAction(observed);
                            if (!observed.KnownSupplyRejectionHandled) yield break;
                        }
                        else
                        {
                            // 撤回草稿后尝试次优候选
                            yield return Press(hud.ActionPanelView.DeployButton, "训练人机撤回未命中槽位部署草稿");
                        }
                    }
                    MarkTrainedAiCandidateFailed(chosen, "deploy_target_unavailable");
                    continue;
                }

                if (chosen.CommandKind == GameCommandKind.DispatchInfluence)
                {
                    yield return Press(MarkedButton("action.tab.0"), "训练人机切至主要行动页签");
                    var entity = State.Map.Influences.FirstOrDefault(v =>
                        v.PlayerId == actor &&
                        (InfluenceIdentity.GetStableId(State, v) == chosen.SourceId || v.InfluenceId == chosen.SourceId || v.SlotId == chosen.SourceId));
                    if (!ActionUnavailableThisWindow(GameCommandKind.DispatchInfluence, actor) &&
                        hud.ActionPanelView.DispatchButton != null &&
                        hud.ActionPanelView.DispatchButton.IsInteractable() &&
                        entity != null &&
                        !string.IsNullOrEmpty(chosen.TargetId))
                    {
                        yield return DispatchAction(entity.SlotId, chosen.TargetId);
                        if (!lastInfluenceActionHandledRejection) yield break;
                    }
                    MarkTrainedAiCandidateFailed(chosen, "dispatch_unavailable");
                    continue;
                }

                MarkTrainedAiCandidateFailed(chosen, "unmapped_command_kind");
            }

            // 兜底：若训练人机候选因 UI 约束未命中，沿原有合法控件逻辑安全推进，绝不死锁。
            if (mobile.CanEndCurrentAction())
            {
                yield return PressEndAction("训练人机兜底结束当前行动");
                yield break;
            }
            yield return SalesAction();
        }

        private IEnumerator TryExecuteTrainedAiAbilityAction(BotCandidate chosen, string optionId, Action<bool> onDone)
        {
            onDone?.Invoke(false);
            var visible = CurrentPaymentView();
            if (visible == null || string.IsNullOrEmpty(optionId)) yield break;
            var option = visible.AbilityActions?.FirstOrDefault(a => a != null && a.OptionId == optionId && a.Enabled);
            if (option == null) yield break;

            bool isSharedSpecial = option.EntryKind == "special";
            if (isSharedSpecial)
            {
                yield return Press(MarkedButton("action.tab.0"), "训练人机切至主要行动页签（共享特殊行动）");
                if (hud.ActionPanelView.SpecialButton != null &&
                    hud.ActionPanelView.SpecialButton.IsActive() &&
                    hud.ActionPanelView.SpecialButton.IsInteractable())
                {
                    yield return Press(hud.ActionPanelView.SpecialButton, "训练人机打开特殊行动页");
                    var rowBtn = FindObjectsOfType<UiEffectRowView>()
                        .Where(v => v.ItemId == optionId)
                        .Select(v => Read(v, "statusButton") as Button)
                        .FirstOrDefault(b => b != null && b.IsActive() && b.IsInteractable())
                        ?? FindObjectsOfType<PlayerAutomationId>()
                            .FirstOrDefault(v => v.Id == "action.declared." + optionId)?.GetComponent<Button>();
                    if (rowBtn != null && rowBtn.IsActive() && rowBtn.IsInteractable())
                    {
                        int before = commands.Count;
                        yield return Press(rowBtn, "训练人机点击共享特殊行动" + option.ActionId);
                        if (commands.Count > before || Request != null) { onDone?.Invoke(true); yield break; }
                    }
                }
                yield break;
            }

            yield return Press(MarkedButton("action.tab.1"), "训练人机切至快速行动页签");
            var marker = FindObjectsOfType<PlayerAutomationId>()
                .FirstOrDefault(v => v.Id == "action.declared." + optionId);
            var button = marker?.GetComponent<Button>();
            if (button == null || !button.IsActive() || !button.IsInteractable()) yield break;

            int actor = LocalPlayer;
            int cmdsBefore = commands.Count;
            yield return Press(button, "训练人机点击快速行动" + option.ActionId);
            if (!option.UsesCharacterModeViewer)
            {
                var gate = FindObjectsOfType<CardViewer>().FirstOrDefault(value =>
                    value.gameObject.activeInHierarchy && value.Mode == CardViewerMode.UseQuickAction &&
                    value.ConfirmQuickActionButton != null && value.ConfirmQuickActionButton.IsActive() &&
                    value.ConfirmQuickActionButton.IsInteractable());
                if (gate != null)
                    yield return Press(gate.ConfirmQuickActionButton, "训练人机快速行动门禁确认");
            }
            var submitted = commands.Skip(cmdsBefore).ToArray();
            var accepted = submitted.Where(record => AccurateDriverQuickReceipt(option, actor,
                Read(record, "Command") as GameCommand, Read(record, "Result") as WorkflowSubmissionResult)).ToArray();
            if (accepted.Length == 1)
            {
                yield return ContinueDriverQuickRequest(Request, DriverQuickModeChoice);
                ObserveDriverQuickActionCompletion();
                onDone?.Invoke(true);
            }
            else if (Request != null || commands.Count > cmdsBefore)
            {
                onDone?.Invoke(true);
            }
        }
    }
}
#endif
