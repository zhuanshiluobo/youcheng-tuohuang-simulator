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
using YC.Domain.Travel;

namespace YC.Presentation.Workflows
{
    public sealed class ExplorationEventPresenter : IInteractionWorkflow
    {
        private enum ExplorationStage
        {
            Inactive,
            SelectingTarget,
            ChoosingPath,
            ChoosingPaymentRecipient,
            ChoosingEventOption,
            SelectingInfluenceTarget
        }

        private readonly IGameplayContext context;
        private readonly CommandGateway commandGateway;
        private readonly IExplorationEventView view;
        private readonly IMapQueryService mapQuery;
        private readonly ExplorationService explorationService;
        private readonly InfluenceService influenceService;
        private readonly RouteTollService routeTollService;
        private readonly EventEffectResolver eventEffectResolver;
        private readonly ExplorePathSelectionController pathSelection;
        private readonly ExplorePaymentRecipientSelectionController paymentSelection;
        private readonly EventOptionSelectionController optionSelection;
        private readonly EventInfluenceTargetSelectionController influenceTargetSelection;
        private readonly FacilityEffectPendingChoicePresenter facilityPendingChoicePresenter;
        private readonly HashSet<string> selectableInfluenceSlotIds =
            new HashSet<string>(StringComparer.Ordinal);

        private ExplorationStage stage = ExplorationStage.Inactive;
        private PendingCardSessionState additionalExplorePending;
        private string additionalExploreOptionId = string.Empty;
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
            this.explorationService = explorationService ??
                                      throw new ArgumentNullException(nameof(explorationService));
            this.influenceService = influenceService ??
                                    throw new ArgumentNullException(nameof(influenceService));
            routeTollService = new RouteTollService(mapQuery);
            eventEffectResolver = new EventEffectResolver(mapQuery, influenceService);
            pathSelection = new ExplorePathSelectionController();
            paymentSelection = new ExplorePaymentRecipientSelectionController();
            optionSelection = new EventOptionSelectionController();
            influenceTargetSelection = new EventInfluenceTargetSelectionController();
            facilityPendingChoicePresenter = new FacilityEffectPendingChoicePresenter();
        }

        public InteractionMode Mode
        {
            get
            {
                return stage == ExplorationStage.Inactive
                    ? InteractionMode.ChooseAction
                    : InteractionMode.Busy;
            }
        }

        public bool IsActive
        {
            get { return stage != ExplorationStage.Inactive; }
        }

        public bool IsSelectingExploreTarget
        {
            get { return stage == ExplorationStage.SelectingTarget; }
        }

        public bool IsChoosingPath
        {
            get { return stage == ExplorationStage.ChoosingPath; }
        }

        public bool IsChoosingPaymentRecipient
        {
            get { return stage == ExplorationStage.ChoosingPaymentRecipient; }
        }

        public bool IsChoosingEventOption
        {
            get { return stage == ExplorationStage.ChoosingEventOption; }
        }

        public bool IsSelectingInfluenceTarget
        {
            get
            {
                return stage == ExplorationStage.SelectingInfluenceTarget &&
                       influenceTargetSelection.IsSelecting;
            }
        }

        public string CurrentPrompt
        {
            get
            {
                switch (stage)
                {
                    case ExplorationStage.SelectingTarget:
                        return "探索：选择一个高亮资源点。";
                    case ExplorationStage.ChoosingPath:
                        return "存在多条路费接收方不同的最优路线，请选择。";
                    case ExplorationStage.ChoosingPaymentRecipient:
                        return "选择每条路线的过路费接收者，然后确认探索。";
                    case ExplorationStage.ChoosingEventOption:
                        return "请选择事件牌的一个选项。";
                    case ExplorationStage.SelectingInfluenceTarget:
                        return "请选择事件效果要放置影响力的槽位。";
                    default:
                        return string.Empty;
                }
            }
        }

        public string TargetLocationId
        {
            get { return pathSelection.TargetLocationId; }
        }

        public MapPath SelectedPath
        {
            get { return pathSelection.SelectedPath; }
        }

        public IReadOnlyList<ExplorePathChoice> PathChoices
        {
            get { return pathSelection.PathChoices; }
        }

        public IReadOnlyDictionary<string, int> PaymentRecipients
        {
            get { return paymentSelection.RecipientsByRouteId; }
        }

        public IReadOnlyList<string> SelectedInfluenceSlotIds
        {
            get { return influenceTargetSelection.SelectedSlotIds; }
        }

        public void Activate()
        {
            BeginTargetSelection();
        }

        public void PrepareNormalExplore()
        {
            ClearAdditionalExploreSource();
        }

        public void PrepareAdditionalExplore(PendingCardSessionState pending, string optionId)
        {
            if (pending == null)
            {
                throw new ArgumentNullException(nameof(pending));
            }

            if (string.IsNullOrEmpty(optionId))
            {
                throw new ArgumentException("额外探索必须指定待选分支。", nameof(optionId));
            }

            additionalExplorePending = pending;
            additionalExploreOptionId = optionId;
        }

        public void BeginTargetSelection()
        {
            ClearWorkflowState();
            view.HideEventOptions();
            if (BeginRouteSelection != null && additionalExplorePending == null)
            {
                SetStage(ExplorationStage.Inactive);
                BeginRouteSelection();
                return;
            }
            SetStage(ExplorationStage.SelectingTarget);

            var highlights = BuildExplorableLocationHighlights();
            view.SetHighlights(highlights);
            view.RefreshActionPanel();
            view.ShowPrompt(highlights.Count == 0
                ? "当前没有可探索资源点。"
                : "探索：选择一个高亮资源点。");
        }

        public bool TryEstimateGoldVoucherCost(
            string locationId,
            out int estimatedCost,
            out string errorPrompt)
        {
            estimatedCost = 0;
            errorPrompt = string.Empty;

            IReadOnlyList<MapPath> paths;
            if (!TryFindPaths(locationId, out paths))
            {
                errorPrompt = "没有可到达该探索目标的路线。";
                return false;
            }

            estimatedCost = CalculateGoldVoucherCost(paths[0]);
            return true;
        }

        public void SelectTarget(string locationId)
        {
            var state = context.CurrentState;
            var player = state == null ? null : state.FindPlayer(context.LocalPlayerId);
            if (player == null || string.IsNullOrEmpty(player.CityLocationId))
            {
                view.ShowPrompt("玩家城市不在场上。");
                return;
            }

            IReadOnlyList<MapPath> paths;
            if (!TryFindPaths(locationId, out paths))
            {
                view.ShowPrompt("没有可到达该探索目标的路线。");
                return;
            }

            pathSelection.BeginTarget(locationId);
            paymentSelection.Clear();
            pathSelection.SetPathChoices(paths, BuildPathChoiceLabel);
            view.ClearHighlights();
            view.RefreshActionPanel();

            if (ShouldPromptForPathChoice(paths))
            {
                ShowPathOptions();
                return;
            }

            SelectPath(paths[0]);
        }

        public void BeginWithPathAndCard(
            string locationId,
            MapPath path,
            EventCardDefinition card)
        {
            pathSelection.BeginWithPath(locationId, path);
            paymentSelection.Clear();
            BuildPaymentChoices(path);
            view.ClearHighlights();
            view.RefreshActionPanel();
            ShowEventCard(card);
        }

        public void SelectPathChoice(int choiceIndex)
        {
            if (!pathSelection.TrySelectPathChoice(choiceIndex))
            {
                view.ShowPrompt("探索路线选项无效。");
                return;
            }

            SelectPath(pathSelection.SelectedPath);
        }

        public void SelectPaymentRecipient(string routeId, int recipientPlayerId)
        {
            if (!paymentSelection.SelectRecipient(routeId, recipientPlayerId))
            {
                view.ShowPrompt("过路费接收方无效。");
                return;
            }

            ShowPaymentOptions();
        }

        public void ConfirmExploreStart()
        {
            SubmitExploreStart();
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

        public void RestorePresentation()
        {
            switch (stage)
            {
                case ExplorationStage.SelectingTarget:
                    view.SetHighlights(BuildExplorableLocationHighlights());
                    view.ShowPrompt(CurrentPrompt);
                    break;
                case ExplorationStage.SelectingInfluenceTarget:
                    PresentInfluenceTargets();
                    view.ShowPrompt(CurrentPrompt);
                    break;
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
            ClearAdditionalExploreSource();
            // 同步会清理无关的探索页；未活动的探索不能清别的行动高亮或切换其工作流。
            if (!ownedPresentation) return;
            view.HideEventOptions();
            view.ClearHighlights();
            SetStage(ExplorationStage.Inactive);
            view.RefreshActionPanel();
        }

        private void SelectPath(MapPath path)
        {
            pathSelection.SelectPath(path);
            BuildPaymentChoices(path);
            if (paymentSelection.HasChoices)
            {
                ShowPaymentOptions();
                return;
            }

            SubmitExploreStart();
        }

        private void ShowPathOptions()
        {
            SetStage(ExplorationStage.ChoosingPath);
            view.ShowExplorePathOptions(new ExplorePathOptionsViewModel(
                pathSelection.PathChoices,
                SelectPathChoice));
            view.ShowPrompt(CurrentPrompt);
        }

        private void ShowPaymentOptions()
        {
            SetStage(ExplorationStage.ChoosingPaymentRecipient);
            view.ShowExplorePaymentOptions(new ExplorePaymentOptionsViewModel(
                paymentSelection.Choices,
                paymentSelection.RecipientsByRouteId,
                SelectPaymentRecipient,
                ConfirmExploreStart));
            view.ShowPrompt(CurrentPrompt);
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
                paymentSelection.Choices,
                paymentSelection.RecipientsByRouteId,
                SelectEventChoice,
                SelectPaymentRecipient));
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

            if (pathSelection.HasTarget)
            {
                SubmitExploreChoice(choiceIndex);
                return;
            }

            SubmitEntranceEventChoice(choiceIndex);
        }

        private void SubmitExploreStart()
        {
            if (pathSelection.SelectedPath == null)
            {
                view.ShowPrompt("缺少探索路线。");
                return;
            }

            commandGateway.Submit(
                BuildExploreCommand(),
                new SubmitCallbacks(
                    view.ShowPrompt,
                    CommandGateway.BuildWaitingForHostPrompt("探索命令"))
                {
                    OnAppliedLocally = result =>
                    {
                        ClearAdditionalExploreSource();
                        view.HideEventOptions();
                        ClearWorkflowState();
                        view.RefreshResourceAndInfluence();
                        var pendingChoice = GetPendingChoice();
                        if (pendingChoice != null && pendingChoice.PlayerId == context.LocalPlayerId)
                        {
                            ShowPendingChoice();
                            return;
                        }

                        SetStage(ExplorationStage.Inactive);
                        view.RefreshActionPanel();
                        view.ShowPrompt("探索已开始。");
                    }
                });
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
                special.Step == YC.Domain.SpecialActions.SpecialActionPendingSteps.AwaitMoveEvent)
                command.Parameters[UseSpecialActionCommandHandler.SessionIdParameter] = special.SessionId;
            commandGateway.Submit(
                command,
                new SubmitCallbacks(view.ShowPrompt, waitingPrompt)
                {
                    OnAppliedLocally = result => CompleteAppliedAction(completedActionName)
                });
        }

        private void SubmitExploreChoice(int choiceIndex)
        {
            if (pathSelection.SelectedPath == null)
            {
                view.ShowPrompt("缺少探索路线。");
                return;
            }

            var command = BuildExploreCommand();
            command.Parameters[ExploreLocationCommandHandler.EventOptionIdParameter] = choiceIndex.ToString();
            influenceTargetSelection.AddCommandParameter(
                command,
                ExploreLocationCommandHandler.EventInfluenceSlotIdsParameter);
            commandGateway.Submit(
                command,
                new SubmitCallbacks(
                    view.ShowPrompt,
                    CommandGateway.BuildWaitingForHostPrompt("探索命令"))
                {
                    OnAppliedLocally = result => CompleteAppliedAction("探索")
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

        private GameCommand BuildExploreCommand()
        {
            var parameters = new Dictionary<string, string>
            {
                [ExploreLocationCommandHandler.PathLocationIdsParameter] =
                    EncodeIds(pathSelection.SelectedPath.LocationIds),
                [ExploreLocationCommandHandler.RouteIdsParameter] =
                    EncodeIds(pathSelection.SelectedPath.RouteIds)
            };
            var encodedPayments = paymentSelection.EncodeRecipients();
            if (!string.IsNullOrEmpty(encodedPayments))
            {
                parameters[ExploreLocationCommandHandler.PaymentRecipientsParameter] = encodedPayments;
            }

            if (additionalExplorePending != null)
            {
                parameters[ResolveFacilityEffectCommandHandler.TargetLocationIdParameter] =
                    pathSelection.TargetLocationId;
                return facilityPendingChoicePresenter.CreateResolveCommand(
                    additionalExplorePending,
                    context.LocalPlayerId,
                    additionalExploreOptionId,
                    parameters);
            }

            var command = new GameCommand
            {
                Kind = GameCommandKind.ExploreLocation,
                PlayerId = context.LocalPlayerId,
                TargetId = pathSelection.TargetLocationId
            };
            foreach (var entry in parameters)
            {
                command.Parameters[entry.Key] = entry.Value;
            }

            return command;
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

        private List<WorkflowHighlight> BuildExplorableLocationHighlights()
        {
            var highlights = new List<WorkflowHighlight>();
            var state = context.CurrentState;
            var player = state == null ? null : state.FindPlayer(context.LocalPlayerId);
            if (state == null || player == null || string.IsNullOrEmpty(player.CityLocationId))
            {
                return highlights;
            }

            for (var i = 0; i < mapQuery.Map.Locations.Count; i++)
            {
                var locationId = mapQuery.Map.Locations[i].LocationId;
                if (locationId == player.CityLocationId || !CanExploreLocation(locationId))
                {
                    continue;
                }

                highlights.Add(new WorkflowHighlight(
                    WorkflowHighlightTargetKind.Location,
                    locationId,
                    WorkflowHighlightSemantic.ExploreTarget));
            }

            return highlights;
        }

        private bool CanExploreLocation(string locationId)
        {
            IReadOnlyList<MapPath> paths;
            if (!TryFindPaths(locationId, out paths))
            {
                return false;
            }

            var state = context.CurrentState;
            for (var i = 0; i < paths.Count; i++)
            {
                var recipients = BuildDefaultPaymentRecipients(paths[i]);
                var validation = explorationService.CanExplore(
                    state,
                    context.LocalPlayerId,
                    locationId,
                    paths[i],
                    -1,
                    string.Empty,
                    recipients,
                    null,
                    false,
                    additionalExplorePending != null);
                if (validation.IsValid)
                {
                    return true;
                }
            }

            return false;
        }

        private bool TryFindPaths(string locationId, out IReadOnlyList<MapPath> paths)
        {
            paths = null;
            var state = context.CurrentState;
            if (state == null || string.IsNullOrEmpty(locationId))
            {
                return false;
            }

            try
            {
                paths = explorationService.FindDefaultPathChoices(
                    state,
                    context.LocalPlayerId,
                    locationId);
            }
            catch (ArgumentException)
            {
                return false;
            }

            return paths != null && paths.Count > 0;
        }

        private void BuildPaymentChoices(MapPath path)
        {
            var state = context.CurrentState;
            var playerId = context.LocalPlayerId;
            paymentSelection.BuildForPathWithPaymentKeys(
                path,
                routeId => routeTollService.GetRoutePaymentKey(
                    routeId,
                    RouteTollPaymentKeyMode.SharedRegion),
                routeId => routeTollService.HasPaymentKeyInfluenceOwnedBy(
                    state,
                    routeTollService.GetRoutePaymentKey(routeId, RouteTollPaymentKeyMode.SharedRegion),
                    playerId,
                    RouteTollPaymentKeyMode.SharedRegion),
                routeId => routeTollService.GetOpponentInfluenceOwnersOnPaymentKey(
                    state,
                    routeTollService.GetRoutePaymentKey(routeId, RouteTollPaymentKeyMode.SharedRegion),
                    playerId,
                    RouteTollPaymentKeyMode.SharedRegion));
        }

        private Dictionary<string, int> BuildDefaultPaymentRecipients(MapPath path)
        {
            var result = new Dictionary<string, int>(StringComparer.Ordinal);
            if (path == null)
            {
                return result;
            }

            var state = context.CurrentState;
            var paidKeys = new HashSet<string>(StringComparer.Ordinal);
            for (var i = 0; i < path.RouteIds.Count; i++)
            {
                var routeId = path.RouteIds[i];
                var key = routeTollService.GetRoutePaymentKey(
                    routeId,
                    RouteTollPaymentKeyMode.SharedRegion);
                if (!paidKeys.Add(key) ||
                    !routeTollService.IsPaymentRequired(
                        state,
                        routeId,
                        context.LocalPlayerId,
                        RouteTollPaymentKeyMode.SharedRegion))
                {
                    continue;
                }

                var owners = routeTollService.GetOpponentInfluenceOwnersOnPaymentKey(
                    state,
                    key,
                    context.LocalPlayerId,
                    RouteTollPaymentKeyMode.SharedRegion);
                if (owners.Count > 0)
                {
                    result[routeId] = owners[0];
                }
            }

            return result;
        }

        private int CalculateGoldVoucherCost(MapPath path)
        {
            if (path == null)
            {
                return 0;
            }

            var total = 0;
            var paidKeys = new HashSet<string>(StringComparer.Ordinal);
            for (var i = 0; i < path.RouteIds.Count; i++)
            {
                var routeId = path.RouteIds[i];
                var key = routeTollService.GetRoutePaymentKey(
                    routeId,
                    RouteTollPaymentKeyMode.SharedRegion);
                if (paidKeys.Add(key) &&
                    routeTollService.IsPaymentRequired(
                        context.CurrentState,
                        routeId,
                        context.LocalPlayerId,
                        RouteTollPaymentKeyMode.SharedRegion))
                {
                    total += ExplorationService.RouteCostGoldVoucher;
                }
            }

            return total;
        }

        private bool ShouldPromptForPathChoice(IReadOnlyList<MapPath> paths)
        {
            if (paths == null || paths.Count <= 1)
            {
                return false;
            }

            var signatures = new HashSet<string>(StringComparer.Ordinal);
            var hasOpponentToll = false;
            for (var i = 0; i < paths.Count; i++)
            {
                var signature = BuildOpponentRecipientSignature(paths[i]);
                if (!string.IsNullOrEmpty(signature))
                {
                    hasOpponentToll = true;
                }

                signatures.Add(signature);
            }

            return hasOpponentToll && signatures.Count > 1;
        }

        private string BuildOpponentRecipientSignature(MapPath path)
        {
            if (path == null)
            {
                return string.Empty;
            }

            var signatures = new List<string>();
            var paidKeys = new HashSet<string>(StringComparer.Ordinal);
            for (var i = 0; i < path.RouteIds.Count; i++)
            {
                var routeId = path.RouteIds[i];
                var key = routeTollService.GetRoutePaymentKey(
                    routeId,
                    RouteTollPaymentKeyMode.SharedRegion);
                if (!paidKeys.Add(key) ||
                    !routeTollService.IsPaymentRequired(
                        context.CurrentState,
                        routeId,
                        context.LocalPlayerId,
                        RouteTollPaymentKeyMode.SharedRegion))
                {
                    continue;
                }

                var owners = routeTollService.GetOpponentInfluenceOwnersOnPaymentKey(
                    context.CurrentState,
                    key,
                    context.LocalPlayerId,
                    RouteTollPaymentKeyMode.SharedRegion);
                owners.Sort();
                if (owners.Count > 0)
                {
                    signatures.Add(string.Join(",", owners));
                }
            }

            return string.Join("|", signatures);
        }

        private string BuildPathChoiceLabel(MapPath path, int index)
        {
            return "路线 " + (index + 1) + "：" + EncodeIds(path.LocationIds) +
                   "；路费：" + BuildPathPaymentLabel(path);
        }

        private string BuildPathPaymentLabel(MapPath path)
        {
            var systemTollCount = 0;
            var recipientNames = new List<string>();
            var paidKeys = new HashSet<string>(StringComparer.Ordinal);
            if (path != null)
            {
                for (var i = 0; i < path.RouteIds.Count; i++)
                {
                    var routeId = path.RouteIds[i];
                    var key = routeTollService.GetRoutePaymentKey(
                        routeId,
                        RouteTollPaymentKeyMode.SharedRegion);
                    if (!paidKeys.Add(key) ||
                        !routeTollService.IsPaymentRequired(
                            context.CurrentState,
                            routeId,
                            context.LocalPlayerId,
                            RouteTollPaymentKeyMode.SharedRegion))
                    {
                        continue;
                    }

                    var owners = routeTollService.GetOpponentInfluenceOwnersOnPaymentKey(
                        context.CurrentState,
                        key,
                        context.LocalPlayerId,
                        RouteTollPaymentKeyMode.SharedRegion);
                    if (owners.Count == 0)
                    {
                        systemTollCount += 1;
                        continue;
                    }

                    owners.Sort();
                    for (var ownerIndex = 0; ownerIndex < owners.Count; ownerIndex++)
                    {
                        var name = view.GetPlayerDisplayName(owners[ownerIndex]);
                        if (!recipientNames.Contains(name))
                        {
                            recipientNames.Add(name);
                        }
                    }
                }
            }

            if (systemTollCount > 0)
            {
                recipientNames.Add("系统");
            }

            return recipientNames.Count == 0 ? "无" : string.Join("、", recipientNames);
        }

        public bool HasPendingInfluenceConfirmation => !string.IsNullOrEmpty(influenceTargetSelection.PendingSlotId);

        public void CancelPendingInfluenceConfirmation(bool restore)
        {
            influenceTargetSelection.ClearPendingSelection();
            if (restore && IsSelectingInfluenceTarget) PresentInfluenceTargets();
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

            var reserved = BuildReservedInfluenceSlots();
            return CanCompleteInfluenceSlots(
                card.ChoicePendingEffects[choiceIndex],
                GetEventOriginLocationId(),
                selected,
                allSlotIds,
                reserved,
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

        private IReadOnlyList<string> BuildReservedInfluenceSlots()
        {
            var result = new List<string>();
            if (!pathSelection.HasTarget)
            {
                return result.AsReadOnly();
            }

            var originLocationId = pathSelection.TargetLocationId;
            MapLocationDefinition location;
            try
            {
                location = mapQuery.GetLocation(originLocationId);
            }
            catch (ArgumentException)
            {
                return result.AsReadOnly();
            }

            for (var i = 0; i < location.InfluenceSlotCount; i++)
            {
                var slotId = InfluenceService.GetLocationSlotId(originLocationId, i);
                if (influenceService.FindInfluence(context.CurrentState, slotId) == null)
                {
                    result.Add(slotId);
                    break;
                }
            }

            return result.AsReadOnly();
        }

        private EventCardDefinition GetPendingEventCardForTargetSelection()
        {
            var pendingChoice = GetPendingChoice();
            if (pendingChoice != null)
            {
                return EventCardDatabase.Get(pendingChoice.CardId);
            }

            // 多步地图选择必须使用当前已展示的卡牌，不能被牌堆顶部另一张牌改变所需槽数。
            return optionSelection.PendingEventCard ?? PeekExploreEventCard(pathSelection.TargetLocationId);
        }

        private EventCardDefinition PeekExploreEventCard(string locationId)
        {
            var state = context.CurrentState;
            if (state == null || string.IsNullOrEmpty(locationId))
            {
                return null;
            }

            var color = StaticMapDefinitions.GetEventColor(mapQuery.Map, locationId);
            var cardId = new EventDeckService().Peek(state.Decks, color);
            return EventCardDatabase.Get(cardId);
        }

        private string GetEventOriginLocationId()
        {
            var pendingChoice = GetPendingChoice();
            return pendingChoice == null ? pathSelection.TargetLocationId : pendingChoice.TargetId;
        }

        private PendingCardChoiceView GetPendingChoice()
        {
            return CardFlowStateAdapter.GetPendingChoiceView(context.CurrentState);
        }

        private string BuildEventCardMetadataLabel(EventCardDefinition card)
        {
            var targetId = pathSelection.TargetLocationId;
            var pendingChoice = GetPendingChoice();
            if (string.IsNullOrEmpty(targetId) && pendingChoice != null)
            {
                targetId = pendingChoice.TargetId;
            }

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
            pathSelection.Clear();
            paymentSelection.Clear();
            optionSelection.Clear();
            influenceTargetSelection.Clear();
            selectableInfluenceSlotIds.Clear();
            lastInfluenceInputFrame = -1;
        }

        private void ClearAdditionalExploreSource()
        {
            additionalExplorePending = null;
            additionalExploreOptionId = string.Empty;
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

        private static string EncodeIds(IReadOnlyList<string> ids)
        {
            return ids == null || ids.Count == 0 ? string.Empty : string.Join(",", ids);
        }
    }
}
