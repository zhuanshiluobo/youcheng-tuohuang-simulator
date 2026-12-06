using System;
using System.Linq;
using System.Collections.Generic;
using YC.Application.Gameplay;
using YC.Domain.Commands;
using YC.Domain.Harvest;
using YC.Domain.Maps;
using YC.Domain.Rules;
using YC.Domain.State;
using YC.Domain.Travel;

namespace YC.Presentation.Workflows
{
    public sealed class ResourceCollectionPresenter : IInteractionWorkflow, IInteraction, IRouteInteraction
    {
        private readonly IGameplayContext context;
        private readonly CommandGateway commandGateway;
        private readonly IResourceCollectionView view;
        private readonly IMapQueryService mapQuery;
        private readonly ResourceCollectionService resourceCollectionService;
        private readonly ResourceCollectionSelectionController selection;
        private readonly Dictionary<string, ResourceCollectionRouteOption> paymentOptionsByRouteId =
            new Dictionary<string, ResourceCollectionRouteOption>(StringComparer.Ordinal);
        private ResourceCollectionSelectionQuery selectionQuery;
        private string inFlightCommandId = string.Empty;
        private bool allLocationsCovered;
        private string editingRouteId = string.Empty;
        private string draftScope = string.Empty;
        public Func<bool> HasRouteSelectionRequest { private get; set; }
        private string CurrentDraftScope => context.CurrentState == null ? string.Empty :
            context.CurrentState.Round + ":" + context.LocalPlayerId + ":" + context.CurrentState.FindPlayer(context.LocalPlayerId)?.CityLocationId;
        public bool CanResumeDraft => IsActive && draftScope == CurrentDraftScope;

        public bool IsSubmissionPending => !string.IsNullOrEmpty(inFlightCommandId);
        public bool AllLocationsCovered => IsActive && !IsSubmissionPending && allLocationsCovered;

        public int? GetSelectedPaymentRecipient(string routeId)
        {
            if (!ContainsString(selection.PaidRouteIds, routeId)) return null;
            return selection.PaymentRecipients.TryGetValue(routeId, out var recipient) ? recipient : -1;
        }

        public void RefreshFromState()
        {
            editingRouteId = string.Empty;
            if (IsActive && !IsSubmissionPending) RefreshPresentation();
            else { allLocationsCovered = false; view.ClearHighlights(); view.RefreshSelectionView(); }
        }

        public InteractionResult OnRouteClicked(string routeId)
        {
            if (!IsActive) return InteractionResult.Passthrough;
            SelectRoutePayment(routeId);
            return InteractionResult.Consumed;
        }

        public ResourceCollectionPresenter(
            IGameplayContext context,
            IGameCommandPort commandPort,
            IResourceCollectionView view,
            IMapQueryService mapQuery,
            ResourceCollectionService resourceCollectionService)
        {
            this.context = context ?? throw new ArgumentNullException(nameof(context));
            commandGateway = new CommandGateway(
                commandPort ?? throw new ArgumentNullException(nameof(commandPort)));
            this.view = view ?? throw new ArgumentNullException(nameof(view));
            this.mapQuery = mapQuery ?? throw new ArgumentNullException(nameof(mapQuery));
            this.resourceCollectionService = resourceCollectionService ??
                                             throw new ArgumentNullException(nameof(resourceCollectionService));
            selection = new ResourceCollectionSelectionController();
        }

        public InteractionMode Mode
        {
            get { return InteractionMode.Busy; }
        }

        public string Id
        {
            get { return "active.resource-collection"; }
        }

        public InteractionPriority Priority
        {
            get { return InteractionPriority.ActiveAction; }
        }

        public bool IsActive
        {
            get
            {
                var state = context.CurrentState;
                var player = state == null ? null : state.FindPlayer(context.LocalPlayerId);
                return state != null &&
                       !(HasRouteSelectionRequest?.Invoke() ?? false) &&
                       state.Phase == GamePhase.ResourceCollection &&
                       player != null &&
                       !player.HasCollectedResourcesThisRound;
            }
        }

        public ResourceCollectionSelectionQuery CurrentQuery
        {
            get { return selectionQuery; }
        }

        public IReadOnlyCollection<string> SelectedLocationIds
        {
            get { return selection.SelectedLocationIds; }
        }

        public IReadOnlyCollection<string> PaidRouteIds
        {
            get { return selection.PaidRouteIds; }
        }

        public void Activate()
        {
            Begin();
        }

        public void Begin()
        {
            if (HasRouteSelectionRequest?.Invoke() == true)
            {
                selection.Clear();
                paymentOptionsByRouteId.Clear();
                selectionQuery = null;
                draftScope = string.Empty;
                return;
            }
            draftScope = CurrentDraftScope;
            allLocationsCovered = false;
            editingRouteId = string.Empty;
            inFlightCommandId = string.Empty;
            selection.Clear();
            paymentOptionsByRouteId.Clear();
            selectionQuery = null;

            var state = context.CurrentState;
            var player = state == null ? null : state.FindPlayer(context.LocalPlayerId);
            if (player == null ||
                player.HasCollectedResourcesThisRound ||
                string.IsNullOrEmpty(player.CityLocationId))
            {
                view.ClearHighlights();
                view.RefreshSelectionView();
                view.ShowPrompt(BuildStatus());
                return;
            }

            RefreshPresentation();
            // 历史采集任务仍由此控制器处理；与当前采集流程一致，首次默认选择城市所在免费资源点。
            if (IsActive && selection.HasCandidateLocation(player.CityLocationId) &&
                selection.IsFreeLocation(player.CityLocationId) &&
                !ContainsString(selection.SelectedLocationIds, player.CityLocationId))
            {
                selection.ToggleLocation(player.CityLocationId, IsLocationAvailable);
                RefreshPresentation();
            }
            view.ShowPrompt(BuildStatus());
        }

        public void Cancel()
        {
            draftScope = string.Empty;
            allLocationsCovered = false;
            editingRouteId = string.Empty;
            inFlightCommandId = string.Empty;
            selection.Clear();
            paymentOptionsByRouteId.Clear();
            selectionQuery = null;
            view.ClearHighlights();
            view.RefreshSelectionView();
        }

        public InteractionResult OnLocationClicked(string locationId)
        {
            return InteractionResult.Passthrough;
        }

        public InteractionResult OnInfluenceSlotClicked(string slotId)
        {
            return InteractionResult.Passthrough;
        }

        public InteractionResult OnMobileCityClicked()
        {
            return InteractionResult.Passthrough;
        }

        public InteractionResult OnEscape()
        {
            return InteractionResult.Passthrough;
        }

        public InteractionPresentation BuildPresentation()
        {
            return IsActive
                ? new InteractionPresentation(
                    null,
                    BuildStatus(),
                    InteractionMode.Busy,
                    false)
                : InteractionPresentation.Empty;
        }

        public void NotifyCommandSettled(string commandId)
        {
            if (commandId != inFlightCommandId) return;
            inFlightCommandId = string.Empty;
            RefreshFromState();
        }

        public void SelectLocation(string locationId)
        {
            // 未连通候选只显示 available，不进入旧“请先支付”点击回调。
            if (!CanToggleLocation(locationId) || IsSubmissionPending || !string.IsNullOrEmpty(editingRouteId)) return;
            var result = selection.ToggleLocation(locationId, IsLocationAvailable);
            RefreshPresentation();

            switch (result)
            {
                case CollectionToggleResult.NotCandidate:
                    view.ShowPrompt("该资源点本次不能采集。");
                    break;
                case CollectionToggleResult.Unavailable:
                    view.ShowPrompt("请先支付通往该资源点所需的航道路费。");
                    break;
                case CollectionToggleResult.Removed:
                case CollectionToggleResult.Added:
                    view.ShowPrompt(BuildStatus());
                    break;
            }
        }

        public bool CanToggleLocation(string locationId)
        {
            if (!IsActive || !selection.HasCandidateLocation(locationId) || !IsLocationAvailable(locationId) && !ContainsString(selection.SelectedLocationIds, locationId))
            {
                return false;
            }

            return true;
        }

        public void SelectRoutePayment(string routeId)
        {
            if (!IsActive || IsSubmissionPending || !string.IsNullOrEmpty(editingRouteId)) return;
            if (!RefreshQuery()) return;
            ResourceCollectionRouteOption option;
            if (selectionQuery == null ||
                string.IsNullOrEmpty(routeId) ||
                !paymentOptionsByRouteId.TryGetValue(routeId, out option))
            {
                view.ShowPrompt("该航道本次采集无需支付路费。");
                return;
            }

            if (!option.CanAfford && !ContainsString(selection.PaidRouteIds, routeId))
            {
                view.ShowPrompt("阶段开始时的金券不足，无法再支付该航道路费。");
                return;
            }

            editingRouteId = routeId;
            view.ShowRoutePaymentOptions(routeId, option.Cost, option.OpponentOwnerPlayerIds);
        }

        public void ConfirmRoutePayment(string routeId, int receiverPlayerId)
        {
            if (!IsActive || IsSubmissionPending || editingRouteId != routeId) return;
            editingRouteId = string.Empty;
            if (!RefreshQuery()) return;
            ResourceCollectionRouteOption option;
            if (selectionQuery == null ||
                !paymentOptionsByRouteId.TryGetValue(routeId, out option) ||
                (!ContainsString(selection.PaidRouteIds, routeId) && !option.CanAfford) ||
                (receiverPlayerId > 0 ? !ContainsPlayer(option.OpponentOwnerPlayerIds, receiverPlayerId)
                    : option.OpponentOwnerPlayerIds.Count > 0))
            {
                view.ShowPrompt("路费接收方不可用。");
                return;
            }

            selection.ConfirmRoutePayment(routeId, receiverPlayerId);
            editingRouteId = string.Empty;
            RefreshPresentation();
            view.ShowPrompt(BuildStatus());
        }

        public void CancelRoutePayment()
        {
            editingRouteId = string.Empty;
            view.ShowPrompt(BuildStatus());
        }

        public void RemoveRoutePayment(string routeId)
        {
            if (!IsActive || IsSubmissionPending || editingRouteId != routeId) return;
            editingRouteId = string.Empty;
            selection.RemoveRoutePayment(routeId);
            RefreshPresentation();
            view.ShowPrompt(BuildStatus());
        }

        public void Submit()
        {
            if (IsSubmissionPending || !string.IsNullOrEmpty(editingRouteId)) return;
            if (!RefreshQuery())
            {
                return;
            }

            selection.RefreshSelection(IsLocationAvailable);
            var locationIds = selection.BuildSelectedLocationIds(mapQuery.Map.Locations);
            var selectedRouteIds = selection.BuildSelectedRouteIds(locationIds);
            var paymentRecipients = selection.EncodePaymentRecipients(selectedRouteIds);
            var command = new GameCommand
            {
                Kind = GameCommandKind.CollectResource,
                PlayerId = context.LocalPlayerId
            };
            command.Parameters[CollectResourceCommandHandler.LocationIdsParameter] = EncodeIds(locationIds);
            command.Parameters[CollectResourceCommandHandler.RouteIdsParameter] =
                EncodeIds(new List<string>(selectedRouteIds));
            if (!string.IsNullOrEmpty(paymentRecipients))
            {
                command.Parameters[CollectResourceCommandHandler.PaymentRecipientsParameter] = paymentRecipients;
            }

            inFlightCommandId = command.CommandId;
            allLocationsCovered = false;
            view.ClearHighlights();
            view.RefreshSelectionView();
            var outcome = commandGateway.Submit(
                command,
                new SubmitCallbacks(
                    view.ShowPrompt,
                    CommandGateway.BuildWaitingForHostPrompt("采集命令"))
                {
                    MissingResultPrompt =
                        CommandGateway.BuildMissingResultPrompt("采集命令"),
                    OnAppliedLocally = result =>
                    {
                        if (inFlightCommandId == command.CommandId) inFlightCommandId = string.Empty;
                        view.RefreshFromState();
                        view.ShowPrompt(BuildResultPrompt(result));
                    }
                });
            if (outcome.Kind != SubmitOutcomeKind.WaitingForHost)
            {
                if (inFlightCommandId == command.CommandId) inFlightCommandId = string.Empty;
                if (outcome.Kind != SubmitOutcomeKind.AppliedLocally) RefreshPresentation();
            }
        }

        public string BuildStatus()
        {
            if (IsSubmissionPending) return CommandGateway.BuildWaitingForHostPrompt("采集命令");
            var state = context.CurrentState;
            var player = state == null ? null : state.FindPlayer(context.LocalPlayerId);
            if (player == null)
            {
                return "采集阶段：当前玩家不存在";
            }

            if (player.HasCollectedResourcesThisRound)
            {
                return "采集阶段：已提交采集，等待其他玩家";
            }

            return selection.BuildStatus(IsRoutePayable);
        }

        private void RefreshPresentation()
        {
            allLocationsCovered = false;
            if (!RefreshQuery())
            {
                view.ClearHighlights();
                view.RefreshSelectionView();
                return;
            }

            selection.RefreshSelection(IsLocationAvailable);
            var highlights = new List<WorkflowHighlight>();
            foreach (var pair in paymentOptionsByRouteId)
            {
                var routeId = pair.Key;
                var option = pair.Value;

                var paid = ContainsString(selection.PaidRouteIds, routeId);
                if (paid || option.CanAfford)
                {
                    highlights.Add(new WorkflowHighlight(
                        WorkflowHighlightTargetKind.Route,
                        routeId,
                        paid ? WorkflowHighlightSemantic.CollectionPaymentSelected : WorkflowHighlightSemantic.CollectionPaymentRequired,
                        paid ? WorkflowHighlightState.Selected : WorkflowHighlightState.Available));
                }
            }

            var state = context.CurrentState;
            var player = state == null ? null : state.FindPlayer(context.LocalPlayerId);

            for (var i = 0; i < mapQuery.Map.Locations.Count; i++)
            {
                var locationId = mapQuery.Map.Locations[i].LocationId;
                if (!selection.HasCandidateLocation(locationId))
                {
                    continue;
                }

                highlights.Add(new WorkflowHighlight(
                    WorkflowHighlightTargetKind.Location,
                    locationId,
                    ContainsString(selection.SelectedLocationIds, locationId)
                        ? WorkflowHighlightSemantic.CollectionSelected
                        : WorkflowHighlightSemantic.CollectionCandidate,
                    ContainsString(selection.SelectedLocationIds, locationId)
                        ? WorkflowHighlightState.Selected : WorkflowHighlightState.Available,
                    CanToggleLocation(locationId)));
            }

            allLocationsCovered = HasFullCoverage(selectionQuery,
                selection.SelectedLocationIds, selection.PaidRouteIds,
                plan => resourceCollectionService.QuerySelection(context.CurrentState, context.LocalPlayerId, plan));
            view.SetHighlights(highlights);
            view.RefreshSelectionView();
        }

        private bool RefreshQuery()
        {
            var state = context.CurrentState;
            if (state == null)
            {
                selectionQuery = null;
                view.ShowPrompt("当前没有可用的游戏状态。");
                return false;
            }

            selectionQuery = resourceCollectionService.QuerySelection(
                state,
                context.LocalPlayerId,
                selection.PaidRouteIds);
            RemoveUnconfirmedPaymentOptions();
            foreach (var pair in selectionQuery.RouteOptionsById)
            {
                paymentOptionsByRouteId[pair.Key] = pair.Value;
            }
            var tolls = new RouteTollService(mapQuery);
            foreach (var routeId in selection.PaidRouteIds)
                paymentOptionsByRouteId[routeId] = new ResourceCollectionRouteOption
                {
                    RouteId = routeId,
                    PaymentKey = routeId,
                    Cost = RouteTollService.RouteCostGoldVoucher,
                    CanAfford = selectionQuery.ConfirmedTollCost <= selectionQuery.AvailableGoldVoucher,
                    OpponentOwnerPlayerIds = tolls.GetOpponentInfluenceOwnersOnPaymentKey(
                        state, routeId, context.LocalPlayerId, RouteTollPaymentKeyMode.RouteId)
                };
            selection.ApplyQuery(selectionQuery);
            if (selectionQuery.IsValid)
            {
                return true;
            }

            view.ShowPrompt(selectionQuery.Validation.Reason);
            return false;
        }

        private void RemoveUnconfirmedPaymentOptions()
        {
            var routeIdsToRemove = new List<string>();
            foreach (var pair in paymentOptionsByRouteId)
            {
                if (!ContainsString(selection.PaidRouteIds, pair.Key))
                {
                    routeIdsToRemove.Add(pair.Key);
                }
            }

            for (var i = 0; i < routeIdsToRemove.Count; i++)
            {
                paymentOptionsByRouteId.Remove(routeIdsToRemove[i]);
            }
        }

        private static bool HasFullCoverage(ResourceCollectionSelectionQuery current,
            IEnumerable<string> selected, IEnumerable<string> paid,
            Func<IReadOnlyCollection<string>, ResourceCollectionSelectionQuery> query)
        {
            if (current == null || !current.IsValid || current.ConfirmedTollCost > current.AvailableGoldVoucher) return false;
            var chosen = new HashSet<string>(selected, StringComparer.Ordinal);
            var free = current.FreeLocations?.FreeLocationIds ?? Array.Empty<string>();
            if (!current.PathsByLocationId.Keys.Concat(free).Any() || current.PathsByLocationId.Keys.Concat(free).Any(id => !chosen.Contains(id)))
                return false;
            var queue = new Queue<KeyValuePair<HashSet<string>,ResourceCollectionSelectionQuery>>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            queue.Enqueue(new KeyValuePair<HashSet<string>,ResourceCollectionSelectionQuery>(new HashSet<string>(paid,StringComparer.Ordinal),current));
            while (queue.Count > 0)
            {
                var plan = queue.Dequeue();
                foreach (var option in plan.Value.RouteOptionsById.Values.Where(o => o.CanAfford && !plan.Key.Contains(o.RouteId)))
                {
                    var next = new HashSet<string>(plan.Key,StringComparer.Ordinal) { option.RouteId };
                    if (!seen.Add(string.Join("|",next.OrderBy(x=>x,StringComparer.Ordinal)))) continue;
                    var result = query(next);
                    if (result == null || !result.IsValid || result.ConfirmedTollCost > result.AvailableGoldVoucher) continue;
                    if (result.PathsByLocationId.Keys.Concat(result.FreeLocations?.FreeLocationIds ?? Array.Empty<string>()).Any(id=>!chosen.Contains(id))) return false;
                    queue.Enqueue(new KeyValuePair<HashSet<string>,ResourceCollectionSelectionQuery>(next,result));
                }
            }
            return true;
        }

        private bool IsLocationAvailable(string locationId)
        {
            MapPath ignored;
            return selection.IsFreeLocation(locationId) || selection.TryGetPath(locationId, out ignored);
        }

        private bool IsRoutePayable(string routeId)
        {
            ResourceCollectionRouteOption ignored;
            return selectionQuery != null && selectionQuery.TryGetRouteOption(routeId, out ignored);
        }

        private static string EncodeIds(IReadOnlyList<string> ids)
        {
            return ids == null || ids.Count == 0 ? string.Empty : string.Join(",", new List<string>(ids).ToArray());
        }

        private static string BuildResultPrompt(CommandResult result)
        {
            if (result == null || result.Events == null || result.Events.Count == 0)
            {
                return "采集已结算。";
            }

            var data = result.Events[0].Data;
            var parts = new List<string>();
            AddRewardPart(parts, data, "rewardGoldVoucher", "金券");
            AddRewardPart(parts, data, "rewardOriginium", "源岩");
            AddRewardPart(parts, data, "rewardOriginiumShard", "源石");
            AddRewardPart(parts, data, "rewardIron", "异铁");
            AddRewardPart(parts, data, "rewardPureOriginium", "至纯源石");

            var summary = parts.Count == 0 ? "无资源" : string.Join("、", parts.ToArray());
            string locations;
            data.TryGetValue("locationIds", out locations);
            return string.IsNullOrEmpty(locations)
                ? "本次采集获得：" + summary + "。"
                : "本次采集 " + locations + "，获得：" + summary + "。";
        }

        private static void AddRewardPart(
            ICollection<string> parts,
            IReadOnlyDictionary<string, string> data,
            string key,
            string label)
        {
            string value;
            int amount;
            if (data != null && data.TryGetValue(key, out value) && int.TryParse(value, out amount) && amount > 0)
            {
                parts.Add(label + " +" + amount);
            }
        }

        private static bool ContainsPlayer(IReadOnlyList<int> values, int target)
        {
            if (values == null)
            {
                return false;
            }

            for (var i = 0; i < values.Count; i++)
            {
                if (values[i] == target)
                {
                    return true;
                }
            }

            return false;
        }

        private static bool ContainsString(IEnumerable<string> values, string target)
        {
            if (values == null)
            {
                return false;
            }

            foreach (var value in values)
            {
                if (value == target)
                {
                    return true;
                }
            }

            return false;
        }
    }
}
