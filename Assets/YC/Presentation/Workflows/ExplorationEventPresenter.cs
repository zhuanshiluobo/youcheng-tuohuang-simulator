using System;
using System.Collections.Generic;
using YC.Application.Gameplay;
using YC.Domain.Cards;
using YC.Domain.CardFlows;
using YC.Domain.Commands;
using YC.Domain.Exploration;
using YC.Domain.Effects;
using YC.Domain.Influence;
using YC.Domain.Maps;
using YC.Domain.Rules;
using YC.Domain.SpecialActions;
using YC.Domain.State;

namespace YC.Presentation.Workflows
{
    public sealed class ExplorationEventPresenter : IInteractionWorkflow
    {
        private enum ExplorationStage
        {
            Inactive,
            ChoosingEventOption,
            SelectingInfluenceTarget
        }

        private readonly IGameplayContext context;
        private readonly CommandGateway commandGateway;
        private readonly IExplorationEventView view;
        private readonly IMapQueryService mapQuery;
        private readonly EventEffectResolver eventEffectResolver;
        private readonly EventOptionSelectionController optionSelection;
        private readonly EventInfluenceTargetSelectionController influenceTargetSelection;
        private readonly HashSet<string> selectableInfluenceSlotIds =
            new HashSet<string>(StringComparer.Ordinal);

        private ExplorationStage stage = ExplorationStage.Inactive;
        private int lastInfluenceInputFrame = -1;
        private int syntheticInputFrame = int.MinValue;
        public Action BeginRouteSelection { private get; set; }

        public ExplorationEventPresenter(
            IGameplayContext context,
            IGameCommandPort commandPort,
            IExplorationEventView view,
            IMapQueryService mapQuery,
            ExplorationService explorationService,
            InfluenceService influenceService)
        {
            this.context = context ?? throw new ArgumentNullException(nameof(context));
            commandGateway = new CommandGateway(
                commandPort ?? throw new ArgumentNullException(nameof(commandPort)));
            this.view = view ?? throw new ArgumentNullException(nameof(view));
            this.mapQuery = mapQuery ?? throw new ArgumentNullException(nameof(mapQuery));
            if (explorationService == null) throw new ArgumentNullException(nameof(explorationService));
            if (influenceService == null) throw new ArgumentNullException(nameof(influenceService));
            eventEffectResolver = new EventEffectResolver(mapQuery, influenceService);
            optionSelection = new EventOptionSelectionController();
            influenceTargetSelection = new EventInfluenceTargetSelectionController();
        }

        public InteractionMode Mode =>
            stage == ExplorationStage.Inactive ? InteractionMode.ChooseAction : InteractionMode.Busy;

        public bool IsActive => stage != ExplorationStage.Inactive;

        public bool IsChoosingEventOption => stage == ExplorationStage.ChoosingEventOption;

        public bool IsSelectingInfluenceTarget =>
            stage == ExplorationStage.SelectingInfluenceTarget && influenceTargetSelection.IsSelecting;

        public string CurrentPrompt
        {
            get
            {
                switch (stage)
                {
                    case ExplorationStage.ChoosingEventOption:
                        return "请选择事件牌的一个选项。";
                    case ExplorationStage.SelectingInfluenceTarget:
                        return "请选择事件效果要放置影响力的槽位。";
                    default:
                        return string.Empty;
                }
            }
        }

        public IReadOnlyList<string> SelectedInfluenceSlotIds => influenceTargetSelection.SelectedSlotIds;

        public bool HasPendingInfluenceConfirmation => !string.IsNullOrEmpty(influenceTargetSelection.PendingSlotId);

        public void Activate()
        {
            BeginTargetSelection();
        }

        public void PrepareNormalExplore()
        {
        }

        public void BeginTargetSelection()
        {
            ClearWorkflowState();
            view.HideEventOptions();
            SetStage(ExplorationStage.Inactive);
            BeginRouteSelection?.Invoke();
        }

        public void ShowPendingChoice()
        {
            var pendingChoice = GetPendingChoice();
            if (pendingChoice == null || pendingChoice.PlayerId != context.LocalPlayerId)
            {
                return;
            }

            var card = EventCardDatabase.Get(pendingChoice.CardId);
            if (card == null)
            {
                view.ShowPrompt("待处理事件卡不存在。");
                return;
            }

            ShowEventCard(card);
        }

        public void SelectEventChoice(int choiceIndex)
        {
            EventOptionSelection selection;
            if (!optionSelection.TrySelectChoice(choiceIndex, out selection))
            {
                view.ShowPrompt("事件选项无效。");
                return;
            }

            var card = optionSelection.PendingEventCard;
            if (selection.RequiresInfluenceTargets)
            {
                BeginInfluenceTargetSelection(card, selection.ChoiceIndex);
                return;
            }

            SubmitSelectedEventChoice(selection.ChoiceIndex);
        }

        public bool SelectInfluenceAtLocation(string locationId, int inputFrame)
        {
            if (!TryAcceptInfluenceInputFrame(inputFrame))
            {
                return false;
            }

            if (!influenceTargetSelection.IsSelecting || string.IsNullOrEmpty(locationId))
            {
                return false;
            }

            MapLocationDefinition location;
            try
            {
                location = mapQuery.GetLocation(locationId);
            }
            catch (ArgumentException)
            {
                return false;
            }

            for (var i = 0; i < location.InfluenceSlotCount; i++)
            {
                var slotId = InfluenceService.GetLocationSlotId(locationId, i);
                if (selectableInfluenceSlotIds.Contains(slotId))
                {
                    SelectInfluenceSlotCore(slotId);
                    return true;
                }
            }

            for (var routeIndex = 0; routeIndex < mapQuery.Map.Routes.Count; routeIndex++)
            {
                var route = mapQuery.Map.Routes[routeIndex];
                if (!RouteTouchesLocation(route, locationId))
                {
                    continue;
                }

                for (var slotIndex = 0; slotIndex < route.InfluenceSlotCount; slotIndex++)
                {
                    var slotId = InfluenceService.GetRouteSlotId(route.RouteId, slotIndex);
                    if (selectableInfluenceSlotIds.Contains(slotId))
                    {
                        SelectInfluenceSlotCore(slotId);
                        return true;
                    }
                }
            }

            view.ShowPrompt("请选择高亮的影响力槽位。");
            return false;
        }

        public bool SelectInfluenceAtLocation(string locationId)
        {
            return SelectInfluenceAtLocation(locationId, NextSyntheticInputFrame());
        }

        public bool SelectInfluenceSlot(string slotId, int inputFrame)
        {
            if (!TryAcceptInfluenceInputFrame(inputFrame))
            {
                return false;
            }

            return SelectInfluenceSlotCore(slotId);
        }

        public bool SelectInfluenceSlot(string slotId)
        {
            return SelectInfluenceSlot(slotId, NextSyntheticInputFrame());
        }

        public void CancelPendingInfluenceConfirmation(bool restore)
        {
            influenceTargetSelection.ClearPendingSelection();
            if (restore && IsSelectingInfluenceTarget) PresentInfluenceTargets();
        }

        public void RestorePresentation()
        {
            if (stage == ExplorationStage.SelectingInfluenceTarget)
            {
                PresentInfluenceTargets();
                view.ShowPrompt(CurrentPrompt);
            }
        }

        public string GetCurrentPrompt()
        {
            return CurrentPrompt;
        }

        public void Cancel()
        {
            var ownedPresentation = IsActive;
            ClearWorkflowState();
            // 同步会清理无关的探索页；未活动的探索不能清别的行动高亮或切换其工作流。
            if (!ownedPresentation) return;
            view.HideEventOptions();
            view.ClearHighlights();
            SetStage(ExplorationStage.Inactive);
            view.RefreshActionPanel();
        }

        private void ShowEventCard(EventCardDefinition card)
        {
            if (card == null || card.ChoiceRewards.Count == 0)
            {
                return;
            }

            optionSelection.Begin(card);
            SetStage(ExplorationStage.ChoosingEventOption);
            view.ShowEventCardOptions(new EventCardOptionsViewModel(
                card,
                BuildEventCardMetadataLabel(card),
                SelectEventChoice));
            view.ShowPrompt(CurrentPrompt);
        }

        private void BeginInfluenceTargetSelection(EventCardDefinition card, int choiceIndex)
        {
            influenceTargetSelection.Begin(choiceIndex);
            selectableInfluenceSlotIds.Clear();
            lastInfluenceInputFrame = -1;
            view.CollapseEventOptions();
            SetStage(ExplorationStage.SelectingInfluenceTarget);
            view.ClearHighlights();

            var count = PresentInfluenceTargets();
            view.RefreshActionPanel();
            if (count > 0)
            {
                view.ShowPrompt(CurrentPrompt);
                return;
            }

            influenceTargetSelection.Clear();
            selectableInfluenceSlotIds.Clear();
            SetStage(ExplorationStage.ChoosingEventOption);
            ShowEventCard(card);
            view.ShowPrompt("没有可用于该事件效果的影响力槽位。");
        }

        private bool SelectInfluenceSlotCore(string slotId)
        {
            var card = GetPendingEventCardForTargetSelection();
            if (card == null || !influenceTargetSelection.IsSelecting)
            {
                view.ShowPrompt("当前没有待处理的事件影响力目标。");
                return false;
            }

            if (influenceTargetSelection.ContainsSlot(slotId))
            {
                view.ShowPrompt("不能重复选择同一个影响力槽位。");
                return false;
            }

            if (!selectableInfluenceSlotIds.Contains(slotId))
            {
                view.ShowPrompt("请选择高亮的影响力槽位。");
                return false;
            }

            if (!influenceTargetSelection.ConfirmSelection(slotId))
            {
                PresentInfluenceTargets();
                return true;
            }
            bool completed;
            if (!influenceTargetSelection.TrySelectSlot(card, slotId, out completed))
            {
                return false;
            }

            if (!completed)
            {
                view.ClearHighlights();
                PresentInfluenceTargets();
                view.RefreshActionPanel();
                view.ShowPrompt("继续选择事件效果的影响力槽位。");
                return true;
            }

            SubmitSelectedEventChoice(influenceTargetSelection.ChoiceIndex);
            return true;
        }

        private void SubmitSelectedEventChoice(int choiceIndex)
        {
            var pendingChoice = GetPendingChoice();
            if (pendingChoice != null &&
                pendingChoice.ChoiceType == ExploreLocationCommandHandler.ExploreEventChoiceType)
            {
                SubmitResolvePendingChoice(
                    choiceIndex,
                    ExploreLocationCommandHandler.EventInfluenceSlotIdsParameter,
                    "探索事件选择已发送给主机，等待确认。",
                    "探索");
                return;
            }

            if (pendingChoice != null &&
                pendingChoice.ChoiceType == MoveCityCommandHandler.MoveCityEventChoiceType)
            {
                SubmitResolvePendingChoice(
                    choiceIndex,
                    MoveCityCommandHandler.EventInfluenceSlotIdsParameter,
                    "城市移动事件选择已发送给主机，等待确认。",
                    "城市移动");
                return;
            }

            SubmitEntranceEventChoice(choiceIndex);
        }

        private void SubmitResolvePendingChoice(
            int choiceIndex,
            string influenceParameterName,
            string waitingPrompt,
            string completedActionName)
        {
            var pendingChoice = GetPendingChoice();
            var command = new GameCommand
            {
                Kind = GameCommandKind.ResolvePendingChoice,
                PlayerId = context.LocalPlayerId,
                TargetId = pendingChoice == null ? string.Empty : pendingChoice.TargetId,
                OptionIds = new List<string> { choiceIndex.ToString() }
            };
            influenceTargetSelection.AddCommandParameter(command, influenceParameterName);
            var special = context.CurrentState.PendingSpecialAction;
            if (special != null && special.PlayerId == context.LocalPlayerId &&
                special.Step == SpecialActionPendingSteps.AwaitMoveEvent)
                command.Parameters[UseSpecialActionCommandHandler.SessionIdParameter] = special.SessionId;
            commandGateway.Submit(
                command,
                new SubmitCallbacks(view.ShowPrompt, waitingPrompt)
                {
                    OnAppliedLocally = result => CompleteAppliedAction(completedActionName)
                });
        }

        private void SubmitEntranceEventChoice(int choiceIndex)
        {
            var card = optionSelection.PendingEventCard;
            var request = context.CurrentState?.EffectRuntime?.InteractionRequests?.Find(item => item.Status == "open" &&
                item.AnsweringPlayerId == context.LocalPlayerId && item.InteractionTypeId == EventCardEffectExecutor.OptionInteractionTypeId);
            if (card?.Choices == null || choiceIndex < 0 || choiceIndex >= card.Choices.Count || request == null)
            { view.ShowPrompt("当前事件选择已失效，请刷新后重试。"); return; }
            string candidate = EventCardOptionIdFactory.CreateChoice(card.CardId, card.Choices[choiceIndex].ChoiceId);
            if (!request.CandidateIds.Contains(candidate))
            { view.ShowPrompt("当前事件选择已失效，请刷新后重试。"); return; }
            var command = new GameCommand
            {
                Kind = GameCommandKind.ResolveEntranceEvent,
                PlayerId = context.LocalPlayerId,
                OptionIds = new List<string> { candidate }
            };
            command.Parameters["interactionId"] = request.InteractionId;
            command.Parameters["expectedRevision"] = request.StateRevision.ToString(System.Globalization.CultureInfo.InvariantCulture);
            influenceTargetSelection.AddCommandParameter(
                command,
                ExploreLocationCommandHandler.EventInfluenceSlotIdsParameter);
            commandGateway.Submit(
                command,
                new SubmitCallbacks(
                    view.ShowPrompt,
                    CommandGateway.BuildWaitingForHostPrompt("事件选择"))
                {
                    OnAppliedLocally = result =>
                    {
                        view.HideEventOptions();
                        ClearWorkflowState();
                        view.ClearHighlights();
                        SetStage(ExplorationStage.Inactive);
                        view.RefreshFromState();
                    }
                });
        }

        private void CompleteAppliedAction(string actionName)
        {
            view.HideEventOptions();
            ClearWorkflowState();
            view.ClearHighlights();
            view.RefreshResourceAndInfluence();
            SetStage(ExplorationStage.Inactive);
            view.CompleteAction(actionName);
        }

        private int PresentInfluenceTargets()
        {
            selectableInfluenceSlotIds.Clear();
            var card = GetPendingEventCardForTargetSelection();
            if (card == null || !influenceTargetSelection.IsSelecting)
            {
                view.ClearHighlights();
                return 0;
            }

            var allSlotIds = BuildAllInfluenceSlotIds();
            for (var i = 0; i < allSlotIds.Count; i++)
            {
                var slotId = allSlotIds[i];
                if (!influenceTargetSelection.ContainsSlot(slotId) &&
                    CanCompleteEventInfluenceSelection(card, slotId, allSlotIds))
                {
                    selectableInfluenceSlotIds.Add(slotId);
                }
            }

            var highlights = new List<WorkflowHighlight>();
            foreach (var slotId in selectableInfluenceSlotIds)
            {
                highlights.Add(new WorkflowHighlight(
                    WorkflowHighlightTargetKind.InfluenceSlot,
                    slotId,
                    WorkflowHighlightSemantic.EventInfluenceTarget,
                    influenceTargetSelection.PendingSlotId == slotId
                        ? WorkflowHighlightState.PendingConfirmation : WorkflowHighlightState.Available));
            }

            view.SetHighlights(highlights);
            return highlights.Count;
        }

        private bool CanCompleteEventInfluenceSelection(
            EventCardDefinition card,
            string candidateSlotId,
            IReadOnlyList<string> allSlotIds)
        {
            var choiceIndex = influenceTargetSelection.ChoiceIndex;
            if (choiceIndex < 0 || choiceIndex >= card.ChoicePendingEffects.Count)
            {
                return false;
            }

            var requiredCount = EventInfluenceTargetSelectionController.GetRequiredSlotCount(
                card,
                choiceIndex);
            var selected = new List<string>(influenceTargetSelection.SelectedSlotIds);
            selected.Add(candidateSlotId);
            if (selected.Count > requiredCount)
            {
                return false;
            }

            return CanCompleteInfluenceSlots(
                card.ChoicePendingEffects[choiceIndex],
                GetEventOriginLocationId(),
                selected,
                allSlotIds,
                Array.Empty<string>(),
                requiredCount);
        }

        private bool CanCompleteInfluenceSlots(
            IReadOnlyList<EventEffect> effects,
            string originLocationId,
            List<string> selected,
            IReadOnlyList<string> allSlotIds,
            IReadOnlyList<string> reservedSlotIds,
            int requiredCount)
        {
            if (selected.Count >= requiredCount)
            {
                return eventEffectResolver.Validate(
                    context.CurrentState,
                    context.LocalPlayerId,
                    effects,
                    originLocationId,
                    selected,
                    reservedSlotIds).IsValid;
            }

            for (var i = 0; i < allSlotIds.Count; i++)
            {
                var slotId = allSlotIds[i];
                if (selected.Contains(slotId) || Contains(reservedSlotIds, slotId))
                {
                    continue;
                }

                selected.Add(slotId);
                if (CanCompleteInfluenceSlots(
                        effects,
                        originLocationId,
                        selected,
                        allSlotIds,
                        reservedSlotIds,
                        requiredCount))
                {
                    selected.RemoveAt(selected.Count - 1);
                    return true;
                }

                selected.RemoveAt(selected.Count - 1);
            }

            return false;
        }

        private List<string> BuildAllInfluenceSlotIds()
        {
            var result = new List<string>();
            for (var i = 0; i < mapQuery.Map.Locations.Count; i++)
            {
                var location = mapQuery.Map.Locations[i];
                for (var slotIndex = 0; slotIndex < location.InfluenceSlotCount; slotIndex++)
                {
                    result.Add(InfluenceService.GetLocationSlotId(location.LocationId, slotIndex));
                }
            }

            for (var i = 0; i < mapQuery.Map.Routes.Count; i++)
            {
                var route = mapQuery.Map.Routes[i];
                for (var slotIndex = 0; slotIndex < route.InfluenceSlotCount; slotIndex++)
                {
                    result.Add(InfluenceService.GetRouteSlotId(route.RouteId, slotIndex));
                }
            }

            return result;
        }

        private EventCardDefinition GetPendingEventCardForTargetSelection()
        {
            var pendingChoice = GetPendingChoice();
            if (pendingChoice != null)
            {
                return EventCardDatabase.Get(pendingChoice.CardId);
            }

            return optionSelection.PendingEventCard;
        }

        private string GetEventOriginLocationId()
        {
            var pendingChoice = GetPendingChoice();
            return pendingChoice == null ? string.Empty : pendingChoice.TargetId;
        }

        private PendingCardChoiceView GetPendingChoice()
        {
            return CardFlowStateAdapter.GetPendingChoiceView(context.CurrentState);
        }

        private string BuildEventCardMetadataLabel(EventCardDefinition card)
        {
            var pendingChoice = GetPendingChoice();
            var targetId = pendingChoice == null ? string.Empty : pendingChoice.TargetId;

            var cardInfo = card == null
                ? string.Empty
                : GetEventColorDisplayName(card.Color) + "    " +
                  GetResourceTypeDisplayName(card.ResourceType) + " * " + card.ResourceAmount;
            return string.IsNullOrEmpty(targetId)
                ? cardInfo
                : "所属资源点：" + targetId + "    " + cardInfo;
        }

        private static string GetEventColorDisplayName(EventColor color)
        {
            switch (color)
            {
                case EventColor.Green:
                    return "绿色区域";
                case EventColor.Yellow:
                    return "黄色区域";
                case EventColor.Red:
                    return "红色区域";
                default:
                    return color.ToString();
            }
        }

        private static string GetResourceTypeDisplayName(ResourceType resourceType)
        {
            switch (resourceType)
            {
                case ResourceType.Originium:
                    return "源岩";
                case ResourceType.OriginiumShard:
                    return "源石";
                case ResourceType.Iron:
                    return "异铁";
                case ResourceType.PureOriginium:
                    return "至纯源石";
                case ResourceType.GoldVoucher:
                    return "金券";
                default:
                    return resourceType.ToString();
            }
        }

        private void ClearWorkflowState()
        {
            optionSelection.Clear();
            influenceTargetSelection.Clear();
            selectableInfluenceSlotIds.Clear();
            lastInfluenceInputFrame = -1;
        }

        private void SetStage(ExplorationStage value)
        {
            stage = value;
            view.SetInteractionMode(Mode);
        }

        private bool TryAcceptInfluenceInputFrame(int inputFrame)
        {
            if (lastInfluenceInputFrame == inputFrame)
            {
                return false;
            }

            lastInfluenceInputFrame = inputFrame;
            return true;
        }

        private int NextSyntheticInputFrame()
        {
            var result = syntheticInputFrame;
            syntheticInputFrame += 1;
            return result;
        }

        private static bool RouteTouchesLocation(MapRouteDefinition route, string locationId)
        {
            if (route == null || string.IsNullOrEmpty(locationId))
            {
                return false;
            }

            return route.FromLocationId == locationId ||
                   route.ToLocationId == locationId ||
                   (route.CoveredLocationIds != null && route.CoveredLocationIds.Contains(locationId));
        }

        private static bool Contains(IReadOnlyList<string> values, string value)
        {
            if (values == null)
            {
                return false;
            }

            for (var i = 0; i < values.Count; i++)
            {
                if (values[i] == value)
                {
                    return true;
                }
            }

            return false;
        }
    }
}
