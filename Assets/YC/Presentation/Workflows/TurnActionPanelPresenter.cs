using System;
using System.Linq;
using YC.Application.Gameplay;
using YC.Domain.CardFlows;
using YC.Domain.Cards;
using YC.Domain.Rules;
using YC.Domain.State;

namespace YC.Presentation.Workflows
{
    public sealed class TurnActionPanelPresenter
    {
        public Func<bool> HasUsableSpecialAction { private get; set; }
        public Func<bool> HasSwitchableMainActionDraft { private get; set; }
        public Func<bool> HasMainActionSubmissionInFlight { private get; set; }
        public Func<bool> HasCommittedSettlement { private get; set; }
        public Func<InteractionRequest> GetPendingMainActionEntryRequest { private get; set; }

        public static InteractionRequest FindOpenMainActionEntryRequest(GameState state, int playerId)
        {
            var requests = state?.EffectRuntime?.InteractionRequests;
            if (requests == null) return null;
            for (int i = requests.Count - 1; i >= 0; i--)
            {
                var request = requests[i];
                if (request != null &&
                    request.Status == "open" &&
                    request.AnsweringPlayerId == playerId &&
                    request.InteractionTypeId == YC.Domain.Effects.LuaDomainEffectTypeIds.MainActionEntrySelectionInteraction &&
                    GameStateVisibilityPolicy.IsVisible(request.Visibility, request.AnsweringPlayerId, GameStateViewer.Player(playerId)))
                {
                    return request;
                }
            }
            return null;
        }
        public static bool HasCommittedSettlementContext(GameState state, GameStateView visible, int playerId)
        {
            if (state == null) return false;
            if (!string.IsNullOrEmpty(visible?.ActiveSettlementWindowId) &&
                !visible.PreparedActionPayments.Any(payment => payment.CanCancel &&
                    payment.PaymentOwnerEffectId == visible.SettlementEndAction?.OwnerEffectId)) return true;
            if (visible?.CharacterUses.Any(use => use.ExecutingPlayerId == playerId && !use.Finished && !use.SelectionCancelled) == true)
                return true;
            if (visible == null && state.CharacterUses.Any(use => use.ExecutingPlayerId == playerId && !use.Finished && !use.SelectionCancelled)) return true;
            if (state.PendingCharacterEffect?.IsValid() == true && state.PendingCharacterEffect.PlayerId == playerId) return true;
            if (visible != null)
                return visible.Interactions?.Any(request => request != null && request.Status == "open" && request.AnsweringPlayerId == playerId &&
                    GameStateVisibilityPolicy.IsVisible(request.Visibility, request.AnsweringPlayerId, GameStateViewer.Player(playerId)) &&
                    !ActionPaymentPreparation.IsPreparedParameters(request.PromptParameters) && request.Kind != "collection.task" && !(request.Kind ?? string.Empty).StartsWith(InteractionRequest.MainlineCompletionInteractionPrefix, StringComparison.Ordinal)) == true;

            return state.EffectRuntime?.InteractionRequests?.Any(request => request != null && request.Status == "open" &&
                request.AnsweringPlayerId == playerId && !ActionPaymentPreparation.IsPreparedActionRequest(request) && !request.IsInternalMainlineInteraction() &&
                GameStateVisibilityPolicy.IsVisible(request.Visibility, request.AnsweringPlayerId, GameStateViewer.Player(playerId))) == true;
        }
        public string CharacterCoverPrompt { get; set; } = string.Empty;
        private static readonly MainActionBudgetService MainActionBudgetService =
            new MainActionBudgetService();

        private readonly IWritableGameplayContext context;
        private readonly ITurnActionView view;
        private readonly InteractionFlowCoordinator flowCoordinator;
        private readonly ResourceCollectionPresenter resourceCollectionPresenter;
        private readonly InfluenceActionPresenter influenceActionPresenter;
        private readonly ExplorationEventPresenter explorationEventPresenter;
        private readonly BuildInteraction buildInteraction;
        private readonly Func<string> getCompletedActionName;
        private readonly Func<bool> canEndCurrentAction;
        private readonly Func<bool> canStopPendingCharacterMode;
        private readonly Func<bool> isSelectingMoveTarget;

        public TurnActionPanelPresenter(
            IWritableGameplayContext context,
            ITurnActionView view,
            InteractionFlowCoordinator flowCoordinator,
            ResourceCollectionPresenter resourceCollectionPresenter,
            InfluenceActionPresenter influenceActionPresenter,
            ExplorationEventPresenter explorationEventPresenter,
            BuildInteraction buildInteraction,
            Func<string> getCompletedActionName,
            Func<bool> canEndCurrentAction,
            Func<bool> isSelectingMoveTarget,
            Func<bool> canStopPendingCharacterMode = null)
        {
            this.context = context ?? throw new ArgumentNullException(nameof(context));
            this.canStopPendingCharacterMode = canStopPendingCharacterMode;
            this.view = view ?? throw new ArgumentNullException(nameof(view));
            this.flowCoordinator = flowCoordinator ??
                                   throw new ArgumentNullException(nameof(flowCoordinator));
            this.resourceCollectionPresenter = resourceCollectionPresenter ??
                                               throw new ArgumentNullException(
                                                   nameof(resourceCollectionPresenter));
            this.influenceActionPresenter = influenceActionPresenter ??
                                            throw new ArgumentNullException(
                                                nameof(influenceActionPresenter));
            this.explorationEventPresenter = explorationEventPresenter ??
                                             throw new ArgumentNullException(
                                                 nameof(explorationEventPresenter));
            this.buildInteraction = buildInteraction ??
                                    throw new ArgumentNullException(nameof(buildInteraction));
            this.getCompletedActionName = getCompletedActionName ??
                                          throw new ArgumentNullException(
                                              nameof(getCompletedActionName));
            this.canEndCurrentAction = canEndCurrentAction ??
                                       throw new ArgumentNullException(
                                           nameof(canEndCurrentAction));
            this.isSelectingMoveTarget = isSelectingMoveTarget ??
                                         throw new ArgumentNullException(
                                             nameof(isSelectingMoveTarget));
        }

        public ActionPanelViewModel BuildViewModel()
        {
            var state = context.CurrentState;
            if (state == null)
            {
                return EmptyViewModel();
            }

            var player = state.FindPlayer(context.LocalPlayerId);
            var pendingMainActionEntry = GetPendingMainActionEntryRequest?.Invoke() ??
                                         FindOpenMainActionEntryRequest(state, context.LocalPlayerId);
            if (pendingMainActionEntry != null &&
                pendingMainActionEntry.Status == "open" &&
                pendingMainActionEntry.AnsweringPlayerId == context.LocalPlayerId &&
                pendingMainActionEntry.InteractionTypeId == YC.Domain.Effects.LuaDomainEffectTypeIds.MainActionEntrySelectionInteraction)
            {
                var canSubmitEntry = HasMainActionSubmissionInFlight?.Invoke() != true;
                var candidates = pendingMainActionEntry.CandidateIds;
                bool AllowEntry(string actionType) =>
                    canSubmitEntry && candidates != null && candidates.Contains(actionType);
                return new ActionPanelViewModel(
                    InteractionMode.ChooseAction,
                    "本机：" + GetPlayerDisplayName(context.LocalPlayerId) +
                    " / 行动：" + GetPlayerDisplayName(state.CurrentPlayerId),
                    "第 " + state.Round + " 回合 / 行动轮 " + state.ActionRound,
                    MainActionEntryInteractionUiCoordinator.DefaultPrompt,
                    player != null,
                    player == null ? PlayerColor.Red : player.Color,
                    player == null ? 0 : player.InfluenceSupply,
                    false,
                    false,
                    AllowEntry(YC.Domain.Rules.MainActionBudgetService.Deploy),
                    AllowEntry(YC.Domain.Rules.MainActionBudgetService.Dispatch),
                    AllowEntry(YC.Domain.Rules.MainActionBudgetService.Explore),
                    player != null && AllowEntry(YC.Domain.Rules.MainActionBudgetService.MoveCity),
                    AllowEntry(YC.Domain.Rules.MainActionBudgetService.Build),
                    ((pendingMainActionEntry.AllowDecline && canSubmitEntry) || canEndCurrentAction()) && !RoundTrackRule.IsFinalState(state),
                    false)
                {
                    CanInspectCityStyles = player != null,
                    CanUseSpecialAction = AllowEntry(YC.Domain.Rules.MainActionBudgetService.Special),
                    AllCollectionLocationsSelected = resourceCollectionPresenter.AllLocationsCovered,
                    CanViewFacilitySupply = player != null
                };
            }

            var isActionPhase = state.Phase == GamePhase.ActionRound1 ||
                                state.Phase == GamePhase.ActionRound2;
            var isLocalTurn = state.CurrentPlayerId == context.LocalPlayerId;
            var committedSettlement = HasCommittedSettlement?.Invoke() == true;
            var hasPendingChoice = ActionPaymentPreparation.HasBlockingChoice(state, context.LocalPlayerId) || committedSettlement;
            var mainActionDone = player != null &&
                                 !MainActionBudgetService.HasAvailableMainAction(
                                     state,
                                     context.LocalPlayerId);
            var hasLocalBuildDraft = buildInteraction.IsActive;
            var canChooseQuickAction = isActionPhase &&
                                       HasMainActionSubmissionInFlight?.Invoke() != true &&
                                       isLocalTurn &&
                                       !hasPendingChoice &&
                                       (!hasLocalBuildDraft || HasSwitchableMainActionDraft?.Invoke() == true);
            var canChooseMainAction = canChooseQuickAction && !mainActionDone;
            var pendingCharacterEffect = state.PendingCharacterEffect;
            var hasUnfinishedCharacterUse = pendingCharacterEffect != null &&
                                            pendingCharacterEffect.IsValid() &&
                                            pendingCharacterEffect.PlayerId ==
                                            context.LocalPlayerId &&
                                            (pendingCharacterEffect.ChoiceType ==
                                             CharacterPendingChoiceTypes.SecondEffectDecision ||
                                             pendingCharacterEffect.ChoiceType ==
                                             CharacterPendingChoiceTypes.SecondEffectExecution);
            var canOpenUnfinishedCharacterUse = isActionPhase &&
                                                isLocalTurn &&
                                                !hasLocalBuildDraft &&
                                                hasUnfinishedCharacterUse;
            var displayedMode = ResolveDisplayedMode(
                state,
                player,
                isActionPhase,
                isLocalTurn,
                hasPendingChoice,
                mainActionDone);
            var waiting = displayedMode == InteractionMode.WaitingForNextPlayer ||
                          (hasPendingChoice &&
                           GetPendingResolutionPlayerId(state) > 0 &&
                           GetPendingResolutionPlayerId(state) != context.LocalPlayerId);

            return new ActionPanelViewModel(
                displayedMode,
                "本机：" + GetPlayerDisplayName(context.LocalPlayerId) +
                " / 行动：" + GetPlayerDisplayName(state.CurrentPlayerId),
                "第 " + state.Round + " 回合 / 行动轮 " + state.ActionRound,
                BuildStatus(
                    state,
                    player,
                    isActionPhase,
                    isLocalTurn,
                    hasPendingChoice,
                    mainActionDone),
                player != null,
                player == null ? PlayerColor.Red : player.Color,
                player == null ? 0 : player.InfluenceSupply,
                player != null && !committedSettlement &&
                !player.UsedCharacterThisRound &&
                !string.IsNullOrEmpty(player.CoveredCharacterCardId) &&
                (canOpenUnfinishedCharacterUse ||
                 (canChooseQuickAction && !player.CharacterCardLockedThisTurn)),
                canChooseQuickAction,
                canChooseMainAction && MainActionBudgetService.HasAvailableMainAction(state, context.LocalPlayerId, YC.Domain.Rules.MainActionBudgetService.Deploy),
                canChooseMainAction && MainActionBudgetService.HasAvailableMainAction(state, context.LocalPlayerId, YC.Domain.Rules.MainActionBudgetService.Dispatch),
                canChooseMainAction && MainActionBudgetService.HasAvailableMainAction(state, context.LocalPlayerId, YC.Domain.Rules.MainActionBudgetService.Explore),
                canChooseMainAction && player != null && MainActionBudgetService.HasAvailableMainAction(state, context.LocalPlayerId, YC.Domain.Rules.MainActionBudgetService.MoveCity),
                canChooseMainAction && MainActionBudgetService.HasAvailableMainAction(state, context.LocalPlayerId, YC.Domain.Rules.MainActionBudgetService.Build),
                ((canStopPendingCharacterMode?.Invoke() ?? false) || canEndCurrentAction()) && !RoundTrackRule.IsFinalState(state),
                waiting) { CanInspectCityStyles = player != null,
                    CanUseSpecialAction = canChooseMainAction && MainActionBudgetService.HasAvailableMainAction(state, context.LocalPlayerId, YC.Domain.Rules.MainActionBudgetService.Special) && (HasUsableSpecialAction?.Invoke() ?? false),
                    AllCollectionLocationsSelected = resourceCollectionPresenter.AllLocationsCovered,
                    CanViewFacilitySupply = player != null };
        }

        public bool CanStartMainAction(string actionType = null)
        {
            return HasCommittedSettlement?.Invoke() != true && CanStartAction(false, actionType);
        }

        public bool CanStartQuickAction()
        {
            return HasCommittedSettlement?.Invoke() != true && CanStartAction(true);
        }

        public string GetQuickActionUnavailableReason()
        {
            var state = context.CurrentState;
            var player = state == null ? null : state.FindPlayer(context.LocalPlayerId);
            if (player == null)
            {
                return "当前玩家不存在。";
            }

            if (buildInteraction.IsActive && HasSwitchableMainActionDraft?.Invoke() != true)
            {
                return "请先完成或取消当前建设草稿。";
            }

            if (state.CurrentPlayerId != context.LocalPlayerId)
            {
                return "尚未轮到本机玩家行动。";
            }

            if (ActionPaymentPreparation.HasBlockingChoice(state, context.LocalPlayerId))
            {
                return "请先处理待选择项。";
            }

            if (state.Phase != GamePhase.ActionRound1 &&
                state.Phase != GamePhase.ActionRound2)
            {
                return "当前阶段不能宣告城市样式。";
            }

            if (flowCoordinator.CurrentMode != InteractionMode.ChooseAction &&
                flowCoordinator.CurrentMode != InteractionMode.Hidden && HasSwitchableMainActionDraft?.Invoke() != true)
            {
                return "请先完成或取消当前正在进行的行动。";
            }

            return string.Empty;
        }

        public string GetUnavailableEndActionPrompt()
        {
            var state = context.CurrentState;
            if (state == null)
            {
                return "当前没有可结束的回合。";
            }

            if (ActionPaymentPreparation.HasBlockingChoice(state, context.LocalPlayerId))
            {
                return "请先处理待选择项。";
            }

            if (state.CurrentPlayerId != context.LocalPlayerId &&
                state.Phase != GamePhase.Cleanup)
            {
                return "尚未轮到本机玩家结束行动。";
            }

            if (state.Phase == GamePhase.ResourceCollection)
            {
                return "当前玩家已经提交过采集，等待其他玩家。";
            }

            if (state.Phase == GamePhase.Cleanup)
            {
                return "当前只有起始玩家可以结束收尾阶段。";
            }

            return "完成主要行动后才能结束本回合。";
        }

        public string BuildEndActionPrompt(GameState state)
        {
            return state == null
                ? "当前没有可结束的回合。"
                : BuildViewModel().StatusText;
        }

        public static string BuildCompletedMainActionMessage(string actionName)
        {
            return string.IsNullOrEmpty(actionName)
                ? "主要行动已完成"
                : actionName + "已完成";
        }

        private bool CanStartAction(bool quickAction, string actionType = null)
        {
            if (HasMainActionSubmissionInFlight?.Invoke() == true) return false;
            var state = context.CurrentState;
            var player = state == null ? null : state.FindPlayer(context.LocalPlayerId);
            if (player == null)
            {
                view.ShowPrompt("当前玩家不存在。");
                return false;
            }

            if (buildInteraction.IsActive && HasSwitchableMainActionDraft?.Invoke() != true)
            {
                view.ShowPrompt("请先完成或取消当前建设草稿。");
                return false;
            }

            if (quickAction &&
                flowCoordinator.CurrentMode != InteractionMode.ChooseAction &&
                flowCoordinator.CurrentMode != InteractionMode.Hidden && HasSwitchableMainActionDraft?.Invoke() != true)
            {
                view.ShowPrompt("请先完成或取消当前正在进行的行动，再执行快速行动。");
                return false;
            }

            if (state.CurrentPlayerId != context.LocalPlayerId)
            {
                view.ShowPrompt("等待玩家 " + state.CurrentPlayerId + " 行动。");
                return false;
            }

            if (ActionPaymentPreparation.HasBlockingChoice(state, context.LocalPlayerId))
            {
                view.ShowPrompt("请先处理待选择项。");
                return false;
            }

            if (!quickAction)
            {
                var budgetValidation = MainActionBudgetService.ValidateCanSpend(
                    state,
                    context.LocalPlayerId, actionType);
                if (!budgetValidation.IsValid)
                {
                    view.ShowPrompt(budgetValidation.Reason);
                    return false;
                }
            }

            if (state.Phase != GamePhase.ActionRound1 &&
                state.Phase != GamePhase.ActionRound2)
            {
                view.ShowPrompt(
                    quickAction
                        ? "当前阶段不能执行快速行动。"
                        : "当前阶段不能执行行动。");
                return false;
            }

            return true;
        }

        private static int? GetPendingPlayerId(GameState state)
        {
            var choice = CardFlowStateAdapter.GetPendingChoiceView(state);
            if (choice != null)
                return choice.PlayerId;
            var character = state.PendingCharacterEffect;
            return character != null && character.IsValid() ? (int?)character.PlayerId : null;
        }

        private InteractionMode ResolveDisplayedMode(
            GameState state,
            PlayerState player,
            bool isActionPhase,
            bool isLocalTurn,
            bool hasPendingChoice,
            bool mainActionDone)
        {
            if (hasPendingChoice)
            {
                var pendingPlayerId = GetPendingResolutionPlayerId(state);
                return pendingPlayerId > 0 && pendingPlayerId != context.LocalPlayerId
                    ? InteractionMode.WaitingForNextPlayer
                    : InteractionMode.Busy;
            }

            if (state.Phase == GamePhase.ResourceCollection)
            {
                return player != null && !player.HasCollectedResourcesThisRound
                    ? InteractionMode.Busy
                    : InteractionMode.WaitingForNextPlayer;
            }

            if (buildInteraction.IsActive)
            {
                return InteractionMode.Busy;
            }

            if (state.Phase == GamePhase.Cleanup ||
                (isActionPhase && (!isLocalTurn || mainActionDone)))
            {
                return InteractionMode.WaitingForNextPlayer;
            }

            return flowCoordinator.CurrentMode;
        }

        private string BuildStatus(
            GameState state,
            PlayerState player,
            bool isActionPhase,
            bool isLocalTurn,
            bool hasPendingChoice,
            bool mainActionDone)
        {
            if (state.Phase == GamePhase.Entrance)
            {
                return "入场阶段：选择初始移动城市位置";
            }

            if (state.Phase == GamePhase.CharacterCover)
            {
                return player != null &&
                       state.CurrentPlayerId == context.LocalPlayerId &&
                       string.IsNullOrEmpty(player.CoveredCharacterCardId)
                    ? CharacterCoverPrompt
                    : "入场阶段：等待当前玩家盖放角色卡";
            }

            if (state.Phase == GamePhase.ResourceCollection)
            {
                return player == null
                    ? "采集阶段：当前玩家不存在"
                    : player.HasCollectedResourcesThisRound
                        ? "采集阶段：已提交采集，等待其他玩家"
                        : resourceCollectionPresenter.BuildStatus();
            }

            if (state.Phase == GamePhase.Cleanup)
            {
                if (state.PendingCharacterEffect != null &&
                    state.PendingCharacterEffect.IsValid() &&
                    state.PendingCharacterEffect.ChoiceType ==
                    CharacterPendingChoiceTypes.LiskarmCleanupRemoval)
                {
                    if (state.PendingCharacterEffect.PlayerId != context.LocalPlayerId)
                        return "结束阶段：等待玩家 " + state.PendingCharacterEffect.PlayerId + " 完成雷蛇影响力移除。";

                    return "结束阶段：雷蛇要求移除自己的1个影响力。请点击地图上高亮的影响力；选择完成前不能结束本回合";
                }

                return "收尾阶段：请完成当前收尾效果，结算后自动继续。";
            }

            if (!isActionPhase)
            {
                return "当前阶段不能执行行动";
            }

            if (hasPendingChoice)
            {
                var interaction = FindOpenActionableInteraction(state);
                if (interaction != null)
                {
                    var isRemote = interaction.AnsweringPlayerId != context.LocalPlayerId;
                    var subject = IsCharacterAbilityInteraction(interaction.InteractionTypeId)
                        ? "角色能力选择"
                        : IsEventCardInteraction(interaction.InteractionTypeId)
                            ? "事件牌选择"
                            : "待处理交互";
                    return isRemote
                        ? "等待玩家 " + interaction.AnsweringPlayerId + " 处理" + subject
                        : "请先处理" + subject;
                }

                var choice = CardFlowStateAdapter.GetPendingChoiceView(state);
                return choice != null && choice.PlayerId != context.LocalPlayerId
                    ? "等待玩家 " + choice.PlayerId + " 处理事件选择"
                    : state.PendingCharacterEffect != null && state.PendingCharacterEffect.IsValid()
                        ? "请先处理角色牌效果"
                        : "请先处理待选择项";
            }

            if (!isLocalTurn)
            {
                return "等待玩家 " + state.CurrentPlayerId + " 行动";
            }

            if (buildInteraction.IsActive)
            {
                return buildInteraction.BuildPresentation().PromptText;
            }

            if (isSelectingMoveTarget())
            {
                return "城市移动：选择高亮资源点";
            }

            if (flowCoordinator.IsActive(explorationEventPresenter))
            {
                return explorationEventPresenter.CurrentPrompt;
            }

            if (flowCoordinator.IsActive(influenceActionPresenter))
            {
                return influenceActionPresenter.CurrentPrompt;
            }

            if (flowCoordinator.IsActive(resourceCollectionPresenter))
            {
                return resourceCollectionPresenter.BuildStatus();
            }

            if (player != null &&
                player.CompletedMainActionsThisTurn > 0 &&
                player.RemainingMainActionsThisTurn > 0)
            {
                return "剩余额外主要行动：" + player.RemainingMainActionsThisTurn +
                       "，可继续主要/快速行动或结束行动";
            }

            if (mainActionDone)
            {
                return BuildCompletedMainActionMessage(getCompletedActionName());
            }

            return player == null ? "未知玩家" : "请选择一项主要行动";
        }

        private static int GetPendingResolutionPlayerId(GameState state)
        {
            if (state == null) return -1;

            var choice = CardFlowStateAdapter.GetPendingChoiceView(state);
            if (choice != null) return choice.PlayerId;

            if (state.PendingCharacterEffect != null && state.PendingCharacterEffect.IsValid())
            {
                return state.PendingCharacterEffect.PlayerId;
            }

            var interaction = FindOpenActionableInteraction(state);
            return interaction == null ? -1 : interaction.AnsweringPlayerId;
        }

        private static InteractionRequest FindOpenActionableInteraction(GameState state)
        {
            if (state == null || state.EffectRuntime == null ||
                state.EffectRuntime.InteractionRequests == null)
            {
                return null;
            }

            for (var i = 0; i < state.EffectRuntime.InteractionRequests.Count; i++)
            {
                var request = state.EffectRuntime.InteractionRequests[i];
                if (request != null && request.Status == "open" &&
                    !request.IsInternalMainlineCompletion())
                {
                    return request;
                }
            }

            return null;
        }

        private static bool IsCharacterAbilityInteraction(string interactionTypeId)
        {
            return !string.IsNullOrEmpty(interactionTypeId) &&
                   interactionTypeId.StartsWith("character.ability.", StringComparison.Ordinal);
        }

        private static bool IsEventCardInteraction(string interactionTypeId)
        {
            return interactionTypeId == "event_card.option" ||
                   interactionTypeId == "event_card.influence_targets";
        }

        private string GetPlayerDisplayName(int playerId)
        {
            var state = context.CurrentState;
            var player = state == null ? null : state.FindPlayer(playerId);
            return YC.Domain.Presentation.PlayerDisplayNameResolver.Resolve(player, playerId);
        }

        private static ActionPanelViewModel EmptyViewModel()
        {
            return new ActionPanelViewModel(
                InteractionMode.Hidden,
                string.Empty,
                string.Empty,
                string.Empty,
                false,
                PlayerColor.Red,
                0,
                false,
                false,
                false,
                false,
                false,
                false,
                false,
                false,
                false);
        }
    }
}
