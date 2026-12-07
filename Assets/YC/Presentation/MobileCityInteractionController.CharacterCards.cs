using System;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;
using YC.Application.Gameplay;
using YC.Domain.Cards;
using YC.Domain.Interactions;
using YC.Domain.Presentation;
using YC.Domain.Rules;
using YC.Domain.State;
using YC.Presentation.Workflows;

namespace YC.Presentation
{
    public sealed partial class MobileCityInteractionController
    {
        private CharacterCardEffectChoiceDialog characterCardEffectChoiceDialog;
        private CharacterCardEffectChoiceDialog characterCoverChoiceDialog;
        private CharacterCardEffectInteractionUiCoordinator characterCardEffectInteraction; private CharacterAbilityInteractionUiCoordinator characterAbilityInteraction;
        private string automaticSecondEffectMode = string.Empty;
        private bool submittingSecondEffectDecision;
        private CardViewer characterViewer;
        private CardViewer quickActionViewer;
        private string characterUseCommandId = string.Empty;
        private string stoppedCharacterUseId = string.Empty;
        private string stoppedCharacterCommandId = string.Empty;

        public bool CanStopPendingCharacterMode => CanSubmitGameplayCommand && string.IsNullOrEmpty(characterUseCommandId) &&
            characterCardPresenter?.GetPendingModeStop(UiReadState(), localPlayerId, VisibleSaleState()) != null;

        public bool TryStopPendingCharacterMode()
        {
            if (!CanSubmitGameplayCommand || !string.IsNullOrEmpty(characterUseCommandId)) return false;
            var visible = VisibleSaleState();
            var ability = characterCardPresenter?.GetPendingModeStop(UiReadState(), localPlayerId, visible);
            if (ability == null) return false;
            var command = characterCardPresenter.CreateStopRemainingModeCommand(ability, localPlayerId, visible.StateRevision);
            stoppedCharacterUseId = ability.PendingUseId; stoppedCharacterCommandId = command.CommandId;
            SubmitCharacterCardCommand(command, string.Empty, string.Empty);
            return true;
        }

        // 共享控制器刷新权威快照后调用；外部响应尚未结束时保留本地结束意图。
        private void RefreshStoppedCharacterMode()
        {
            if (stoppedCharacterCommandId.Length == 0 || UiReadState() == null) return;
            var visible = VisibleSaleState();
            var use = visible?.CharacterUses.Find(value => value.UseId == stoppedCharacterUseId);
            if (use?.StopCommandId != stoppedCharacterCommandId) return;
            if (!use.Finished) return;
            stoppedCharacterCommandId = string.Empty; stoppedCharacterUseId = string.Empty;
            ClearCharacterUseSelectionPage();
            if (turnActionPresenter.BuildActionPanelViewModel().CanDeploy)
                gameplayInteractionHud.GetComponentInChildren<UiMainActionTabs>(true)?.Select(0);
        }

        private void NotifyCharacterUseSettled(string commandId)
        {
            if (string.IsNullOrEmpty(commandId) || commandId == characterUseCommandId)
                characterUseCommandId = string.Empty;
            if (commandId == stoppedCharacterCommandId &&
                VisibleSaleState()?.CharacterUses.Exists(use => use.UseId == stoppedCharacterUseId && use.StopCommandId == commandId) != true)
            { stoppedCharacterCommandId = string.Empty; stoppedCharacterUseId = string.Empty; }
        }
        private readonly List<string> coverCandidates = new List<string>();
        private string selectedCoverCardId = string.Empty;
        private string coverCandidateKey = string.Empty;
        private bool coverSubmissionInFlight;
        private string submittedCoverCardId = string.Empty;
        private string submittedCoverCommandId = string.Empty;
        private string submittedCoverGameId;
        private readonly InteractionCommandIntent coverIntent = new InteractionCommandIntent();
        private InteractionRequestProjection coverRequest;
        private string coverGameId;
        private int coverContextVersion;

        private void NotifyCoverCommandSettled(string commandId)
        {
            if (coverIntent.IsBusy || string.IsNullOrEmpty(commandId) || commandId != submittedCoverCommandId) return;
            if (!coverSubmissionInFlight && !string.IsNullOrEmpty(commandId)) return;
            coverSubmissionInFlight = false;
            submittedCoverCardId = string.Empty;
            submittedCoverCommandId = string.Empty;
            coverCandidateKey = string.Empty;
            coverContextVersion++;
        }

        private void NotifyCoverCommandResolved(string gameId, string commandId, bool accepted, CommandErrorCode errorCode)
        {
            if (gameId != submittedCoverGameId || string.IsNullOrEmpty(commandId) || commandId != submittedCoverCommandId) return;
            coverIntent.Resolve(gameId, commandId, accepted, errorCode,
                commandSubmission?.RequiresExplicitRefreshForCurrentResult == true);
            if (!coverIntent.IsBusy) NotifyCoverCommandSettled(commandId);
        }

        private void BuildCharacterCardEffectInteraction()
        {
            characterCardEffectChoiceDialog = new CharacterCardEffectChoiceDialog(
                gameplayInteractionHud.DialogRegistry,
                GetUiCanvasTransform());
            characterCardEffectChoiceDialog.RenderPaymentConfirmation = eventChoiceDialog.ShowConditionPayment;
            characterCardEffectChoiceDialog.IsPaymentConfirmationShowing = () => eventChoiceDialog.IsShowing;
            characterCardEffectChoiceDialog.HidePaymentConfirmation = eventChoiceDialog.Hide;
            // 盖放是回合阶段页面，不能与会在旧效果结束时被 Clear 的结算弹窗共用实例。
            characterCoverChoiceDialog = new CharacterCardEffectChoiceDialog(
                gameplayInteractionHud.DialogRegistry,
                GetUiCanvasTransform());
            characterCardEffectInteraction = new CharacterCardEffectInteractionUiCoordinator(
                () => UiReadState(),
                () => localPlayerId,
                characterCardPresenter,
                characterCardEffectChoiceDialog,
                () => characterMapInteraction != null && characterMapInteraction.TryBeginTinManPendingMove(),
                () => buildInfoPanel?.EndFacilityEffectSelection(),
                (mode, parameters) => SubmitUseCharacterCard(mode, string.Empty, parameters),
                SubmitResolvePendingCharacterChoice,
                SetPrompt);
            characterAbilityInteraction = new CharacterAbilityInteractionUiCoordinator(() => UiReadState(), () => localPlayerId, characterCardEffectChoiceDialog, highlights => workflowView.SetHighlights(highlights), () => workflowView.ClearHighlights(), SubmitPendingEffectCommand, SetPrompt);
            characterAbilityInteraction.GetVisibleState = VisibleSaleState;
            characterCardEffectInteraction.GetVisibleState = VisibleSaleState;
            characterCardEffectInteraction.RenderLegacyMessageDocument = gameplayInteractionHud.Frame.SetLegacyInteractionMessageDocument;
            gameplayInteractionHud.Frame.BindLegacyGameplayDefinitionNames(id => CharacterCardDatabase.IsInitialized
                ? CharacterCardDatabase.Get(id)?.Name : null);
            characterCardEffectInteraction.SubmitSelection = characterAbilityInteraction.TrySubmitUseSelection;
            characterAbilityInteraction.RenderUseSelection = request =>
            {
                if (request.InteractionTypeId == YC.Domain.Effects.LuaDomainEffectTypeIds.CharacterCardModeInteraction)
                    return OpenCharacterModeChoiceViewer(request);
                var view = characterCardPresenter.BuildProjectedView(UiReadState(), localPlayerId, VisibleSaleState());
                return view.CurrentUseSelection?.InteractionId == request.InteractionId && ShowCharacterUsePage(view);
            };
            characterAbilityInteraction.ClearUseSelection = ClearCharacterUseSelectionPage;
        }

        private void DisposeCharacterCardEffectInteraction()
        {
            characterCoverChoiceDialog?.Hide();
            characterCoverChoiceDialog = null;
            characterCardEffectInteraction?.HideDialog(); characterAbilityInteraction?.Dispose();
            characterCardEffectInteraction = null; characterAbilityInteraction = null;
        }

        private void RefreshCharacterCoverSelection(CharacterCardPanelViewModel model)
        {
            var state = UiReadState();
            if (!string.IsNullOrEmpty(state?.GameId) && coverIntent.IsBusy && !coverIntent.BelongsToContext(state.GameId, localPlayerId)) coverIntent.Reset();
            var eligible = state != null && state.Phase == GamePhase.CharacterCover &&
                           model != null && model.CanCover && (model.UsesEntityLifecycle
                               ? model.CurrentCoverSelection != null : HasLocalOperationPermission(state));
            if (ShouldControlCurrentPlayerLocally() && coverIntent.WaitingForRefresh)
            {
                if (coverIntent.TryRebuild(state?.GameId, model?.CurrentCoverSelection, string.Empty, out var rebuilt))
                {
                    coverRequest = model.CurrentCoverSelection; submittedCoverCommandId = rebuilt.CommandId;
                    coverSubmissionInFlight = true;
                    SubmitCharacterCardCommand(rebuilt, "角色牌已盖放。", "盖放角色牌命令已发送给主机，等待确认。");
                    return;
                }
                if (!coverIntent.IsBusy) { coverSubmissionInFlight = false; submittedCoverCommandId = string.Empty; }
            }
            if (coverIntent.IsBusy) return;
            if (!eligible)
            {
                if (coverCandidateKey.Length > 0) characterCoverChoiceDialog?.Hide();
                if (coverCandidateKey.Length > 0 || coverSubmissionInFlight) coverContextVersion++;
                coverSubmissionInFlight = false;
                submittedCoverCardId = string.Empty;
                submittedCoverCommandId = string.Empty;
                coverCandidateKey = string.Empty;
                selectedCoverCardId = string.Empty;
                coverCandidates.Clear();
                return;
            }

            coverCandidates.Clear();
            if (model.HandCards != null)
                foreach (var card in model.HandCards)
                    if (card != null && card.CanCover && !string.IsNullOrEmpty(card.CardId) &&
                        !coverCandidates.Contains(card.CardId)) coverCandidates.Add(card.CardId);

            var nextKey = state.GameId + ":" + state.Round + ":" + localPlayerId + ":" +
                          InteractionCommandIntent.ContractKey(model.CurrentCoverSelection) + ":" +
                          string.Join("|", coverCandidates);
            if (coverSubmissionInFlight)
            {
                if (nextKey == coverCandidateKey && coverCandidates.Contains(submittedCoverCardId)) return;
                coverSubmissionInFlight = false;
                submittedCoverCardId = string.Empty;
                submittedCoverCommandId = string.Empty;
                selectedCoverCardId = string.Empty;
            }
            if (!coverCandidates.Contains(selectedCoverCardId)) selectedCoverCardId = string.Empty;
            if (nextKey == coverCandidateKey && characterCoverChoiceDialog != null &&
                characterCoverChoiceDialog.IsShowing)
            {
                // 联机确认前缀只改变提交许可，盖牌合同及候选不变；复用页面也须重算动态资格。
                ShowCurrentCoverSelection();
                return;
            }
            if (nextKey != coverCandidateKey) coverContextVersion++;
            coverCandidateKey = nextKey;
            coverRequest = model.CurrentCoverSelection; coverGameId = state.GameId;
            ShowCurrentCoverSelection();
            if (coverCandidates.Count == 0)
                SetPrompt(model.InteractionStatusText ?? new GameplayTextRef("core:legacy.character.unavailable.cover_none"));
        }

        private void SelectCoverCard(string cardId)
        {
            using var visibleRead = BeginVisibleRead();
            if (string.IsNullOrEmpty(cardId) || !coverCandidates.Contains(cardId) ||
                !IsCurrentCoverCandidate(cardId)) return;
            selectedCoverCardId = cardId;
            ShowCurrentCoverSelection();
        }

        private void ShowCurrentCoverSelection()
        {
            using var visibleRead = BeginVisibleRead();
            var version = coverContextVersion;
            if (characterCoverChoiceDialog != null)
                characterCoverChoiceDialog.ResolveCharacterDefinition = id => VisibleSaleState()?.ItemZones.Items.Find(item => item.ItemId == id)?.DefinitionId ?? id;
            characterCoverChoiceDialog?.ShowCoverSelection(
                coverCandidates, selectedCoverCardId,
                id => version == coverContextVersion && IsCurrentCoverCandidate(id),
                id => { if (version == coverContextVersion) SelectCoverCard(id); },
                () => { if (version == coverContextVersion) ConfirmCoverSelection(); },
                version + ":" + coverCandidateKey);
        }

        private bool IsCurrentCoverCandidate(string cardId)
        {
            using var visibleRead = BeginVisibleRead();
            if (!CanSubmitGameplayCommand || coverSubmissionInFlight || session == null || UiReadState() == null || characterCardPresenter == null ||
                UiReadState().Phase != GamePhase.CharacterCover) return false;
            var current = characterCardPresenter.BuildProjectedView(UiReadState(), localPlayerId, VisibleSaleState());
            if (current == null || !current.CanCover || current.HandCards == null) return false;
            if (current.UsesEntityLifecycle && (!InteractionCommandIntent.SameContract(coverGameId, coverRequest,
                UiReadState().GameId, current.CurrentCoverSelection) || !current.CurrentCoverSelection.CandidateIds.Contains(cardId))) return false;
            if (!current.UsesEntityLifecycle && !HasLocalOperationPermission(UiReadState())) return false;
            foreach (var card in current.HandCards)
                if (card != null && card.CanCover && card.CardId == cardId) return true;
            return false;
        }

        private void ConfirmCoverSelection()
        {
            using var visibleRead = BeginVisibleRead();
            if (coverSubmissionInFlight) return;
            if (!IsCurrentCoverCandidate(selectedCoverCardId))
            {
                SetPrompt(new GameplayTextRef("core:legacy.character.unavailable.cover_selection_stale"));
                RefreshCharacterCoverSelection(characterCardPresenter?.BuildProjectedView(UiReadState(), localPlayerId, VisibleSaleState()));
                return;
            }

            var cardId = selectedCoverCardId;
            coverSubmissionInFlight = true;
            submittedCoverCardId = cardId;
            characterCoverChoiceDialog?.Hide();
            SubmitCoverCharacterCard(cardId);
        }

        private bool TryCancelCharacterFacilityEffectSelection()
        {
            if (buildInfoPanel == null || !buildInfoPanel.TryCancelFacilityEffectSelection())
            {
                return false;
            }

            return true;
        }

        private void OnUseCharacterActionClicked(string cardId)
        {
            using var visibleRead = BeginVisibleRead();
            if (!CanBeginGameplayAction || !string.IsNullOrEmpty(characterUseCommandId) ||
                !string.IsNullOrEmpty(pendingEffectCommandId) || turnActionPresenter?.IsMainActionSubmissionInFlight == true) return;
            var view = characterCardPresenter == null
                ? null
                : characterCardPresenter.BuildProjectedView(UiReadState(), localPlayerId, VisibleSaleState(), cardId);
            if (view == null || !view.CanUse)
            {
                SetPrompt(view?.InteractionStatusText ?? new GameplayTextRef("core:legacy.character.unavailable.not_initialized"));
                return;
            }
            turnActionPresenter?.RunAfterClearingMainActionDraft(() => BeginCharacterAfterDraftCleared(cardId));
        }
        private void BeginCharacterAfterDraftCleared(string cardId)
        {
            if (!CanBeginGameplayAction) return;
            var view = characterCardPresenter.BuildProjectedView(UiReadState(), localPlayerId, VisibleSaleState(), cardId);
            if (view?.CanUse != true) return;

            showCharacterUseOptions = false;
            characterSettlementInProgress = true;
            characterCardEffectInteraction?.HideDialog();
            characterMapInteraction?.Cancel();
            gameplayInteractionHud.Frame.ResumeEffectPage();
            SubmitCharacterCardCommand(characterCardPresenter.CreateBeginUseCommand(localPlayerId, view.CoveredCardId),
                string.Empty, string.Empty);
        }

        private void SubmitSecondEffectDecision(bool continueSecondEffect)
        {
            if (!continueSecondEffect)
            {
                automaticSecondEffectMode = string.Empty;
            }
            showCharacterUseOptions = continueSecondEffect;
            var parameters = new Dictionary<string, string>
            {
                [CharacterEffectParameterKeys.Choice] = continueSecondEffect
                    ? CharacterEffectChoiceIds.ContinueSecondEffect
                    : CharacterEffectChoiceIds.FinishCharacterUse
            };
            var command = characterCardPresenter.CreateResolvePendingCommand(localPlayerId, parameters);
            SubmitCharacterCardCommand(
                command,
                continueSecondEffect ? "请选择并结算第二个角色牌效果。" : "角色牌使用已结束。",
                "第二效果选择已发送给主机，等待确认。");
        }

        private void ContinueWithSecondEffect(string effectMode)
        {
            automaticSecondEffectMode = effectMode ?? string.Empty;
            submittingSecondEffectDecision = true;
            try
            {
                SubmitSecondEffectDecision(true);
            }
            finally
            {
                submittingSecondEffectDecision = false;
            }

            TryBeginAutomaticSecondEffect();
        }

        private void TryBeginAutomaticSecondEffect()
        {
            if (submittingSecondEffectDecision || string.IsNullOrEmpty(automaticSecondEffectMode))
            {
                return;
            }

            var view = characterCardPresenter == null || session == null
                ? null
                : characterCardPresenter.BuildProjectedView(UiReadState(), localPlayerId, VisibleSaleState());
            if (view == null || !view.IsSecondEffectExecution)
            {
                if (view == null || !view.IsSecondEffectDecision || IsSecondEffectUnavailable())
                {
                    automaticSecondEffectMode = string.Empty;
                }
                return;
            }

            var effectMode = automaticSecondEffectMode;
            automaticSecondEffectMode = string.Empty;
            BeginCharacterEffect(effectMode);
        }

        private bool IsSecondEffectUnavailable()
        {
            var pending = UiReadState()?.PendingCharacterEffect;
            return pending != null && pending.IsValid() &&
                   pending.PlayerId == localPlayerId && pending.ChoiceType == CharacterPendingChoiceTypes.SecondEffectDecision &&
                   !pending.OptionIds.Contains(CharacterEffectChoiceIds.ContinueSecondEffect);
        }

        private InteractionRequestProjection characterViewerUseRequest;
        private Func<bool> characterViewerRequestIsCurrent;
        private string characterUsePageKey = string.Empty;

        private string CharacterUseKey(CharacterCardPanelViewModel model)
        {
            return model == null ? string.Empty : localPlayerId + ":" + UiReadState()?.Round + ":" +
                UiReadState()?.Phase + ":" + model.CoveredCardId + ":" + model.IsSecondEffectDecision +
                ":" + model.IsSecondEffectExecution + ":" + model.CanUseStrategy + ":" + model.CanUseTactic +
                ":" + model.CurrentUseId + ":" + model.CurrentUseSelection?.InteractionId + ":" +
                model.CurrentUseSelection?.StateRevision + ":" + model.CurrentUseSelection?.CandidateSetId + ":" + model.CurrentUseSelection?.CandidateSetVersion;
        }

        private void ClearQuickActionGateViewer()
        {
            if (quickActionViewer != null)
            {
                gameplayInteractionHud?.Frame.ReleasePage(quickActionViewer.gameObject);
                quickActionViewer.Dismiss();
            }
        }

        private void OnDeclaredQuickActionRequested(YC.Domain.Effects.AbilityActionOption option)
        {
            using var visibleRead = BeginVisibleRead();
            if (option == null || !option.Enabled) return;
            if (!CanBeginGameplayAction || !CanSubmitGameplayCommand ||
                !string.IsNullOrEmpty(characterUseCommandId) || !string.IsNullOrEmpty(pendingEffectCommandId) ||
                turnActionPresenter?.IsMainActionSubmissionInFlight == true) return;
            var visible = VisibleSaleState();
            var currentOption = visible?.AbilityActions.Find(value =>
                value.OptionId == option.OptionId &&
                value.EntryKind == option.EntryKind &&
                value.Enabled &&
                value.RequestRef != null && option.RequestRef != null &&
                value.RequestRef.InteractionId == option.RequestRef.InteractionId &&
                value.RequestRef.FactsDigest == option.RequestRef.FactsDigest);
            if (currentOption == null) return;
            // 角色牌使用入口直接进入内核角色模式选择页，不再额外套一层门禁。
            if (currentOption.EntryKind != "quick" || currentOption.UsesCharacterModeViewer)
            {
                ClearQuickActionGateViewer();
                SubmitPendingEffectCommand(YC.Application.Interactions.AbilityActionCommand.Create(localPlayerId, currentOption));
                return;
            }
            if (!OpenQuickActionGateViewer(currentOption, visible))
                SubmitPendingEffectCommand(YC.Application.Interactions.AbilityActionCommand.Create(localPlayerId, currentOption));
        }

        internal static Sprite ResolveQuickActionGateSprite(
            CardVisualCatalog catalog,
            GameStateView visible,
            YC.Domain.Effects.AbilityActionOption option)
        {
            if (option == null) return null;
            if (!string.IsNullOrEmpty(option.CardArtwork))
                return ExternalContentRuntime.GetDeclaredArtworkByPath(option.CardArtwork);
            string definitionId;
            string faceId;
            if (!string.IsNullOrEmpty(option.CardDefinitionId) || !string.IsNullOrEmpty(option.CardFaceId))
            {
                definitionId = !string.IsNullOrEmpty(option.CardDefinitionId)
                    ? option.CardDefinitionId
                    : option.SourceRef?.DefinitionId ?? string.Empty;
                faceId = option.CardFaceId ?? string.Empty;
            }
            else
            {
                definitionId = option.SourceRef?.DefinitionId ?? string.Empty;
                faceId = option.SourceRef?.ActiveFaceId ?? string.Empty;
                if (string.IsNullOrEmpty(faceId) && !string.IsNullOrEmpty(option.SourceRef?.ItemId))
                {
                    var item = visible?.ItemZones?.Items.Find(value => value.ItemId == option.SourceRef.ItemId);
                    faceId = PlayerDetailEntryProjector.SourceFaceId(item);
                }
            }
            if (string.IsNullOrEmpty(definitionId)) return null;
            if (!string.IsNullOrEmpty(faceId))
            {
                var faced = ExternalContentRuntime.GetDeclaredCardArtwork(definitionId, faceId);
                if (faced != null) return faced;
            }
            var sprite = catalog != null
                ? catalog.GetCardSprite(definitionId, faceId)
                : ExternalContentRuntime.GetDeclaredCardArtwork(definitionId, faceId);
            if (sprite == null)
                sprite = ExternalContentRuntime.GetArtworkSprite("contract", definitionId)
                    ?? ExternalContentRuntime.GetArtworkSprite("enterprise", definitionId)
                    ?? ExternalContentRuntime.GetArtworkSprite("department", definitionId);
            return sprite;
        }

        private bool OpenQuickActionGateViewer(YC.Domain.Effects.AbilityActionOption option, GameStateView visible)
        {
            if (gameplayInteractionHud == null || actionConfirmationDialog?.IsShowingActionConfirmation == true) return false;
            var sprite = ResolveQuickActionGateSprite(gameplayInteractionHud.DialogRegistry.CardVisualCatalog, visible, option);
            if (sprite == null) return false;
            var state = UiReadState();
            if (state == null || visible == null) return false;
            if (quickActionViewer == null) quickActionViewer = gameplayInteractionHud.DialogRegistry.InstantiateCardViewer();
            gameplayInteractionHud.Frame.ReleasePage(quickActionViewer.gameObject);
            quickActionViewer.Dismiss();
            var expectedGameId = state.GameId;
            var expectedPlayerId = localPlayerId;
            var expectedOptionId = option.OptionId;
            var expectedRequestId = option.RequestRef.InteractionId;
            var expectedFactsDigest = option.RequestRef.FactsDigest;
            Func<bool> current = () =>
            {
                var currentState = UiReadState();
                var currentVisible = VisibleSaleState();
                if (session == null || currentState == null || currentVisible == null ||
                    currentState.GameId != expectedGameId || localPlayerId != expectedPlayerId ||
                    !CanBeginGameplayAction)
                    return false;
                var active = currentVisible.AbilityActions.Find(value => value.OptionId == expectedOptionId);
                return active != null && active.Enabled && active.EntryKind == "quick" &&
                       active.RequestRef != null &&
                       active.RequestRef.InteractionId == expectedRequestId &&
                       active.RequestRef.FactsDigest == expectedFactsDigest;
            };
            string cardId = !string.IsNullOrEmpty(option.CardDefinitionId)
                ? option.CardDefinitionId
                : option.SourceRef?.ItemId ?? option.SourceRef?.DefinitionId ?? string.Empty;
            quickActionViewer.OpenQuickAction(cardId, sprite, current, () =>
            {
                using var visibleRead = BeginVisibleRead();
                if (!current() || !CanSubmitGameplayCommand ||
                    !string.IsNullOrEmpty(characterUseCommandId) || !string.IsNullOrEmpty(pendingEffectCommandId) ||
                    turnActionPresenter?.IsMainActionSubmissionInFlight == true) return;
                var latest = VisibleSaleState()?.AbilityActions.Find(value =>
                    value.OptionId == expectedOptionId && value.Enabled && value.EntryKind == "quick" &&
                    value.RequestRef != null && value.RequestRef.InteractionId == expectedRequestId &&
                    value.RequestRef.FactsDigest == expectedFactsDigest);
                if (latest == null) return;
                SubmitPendingEffectCommand(YC.Application.Interactions.AbilityActionCommand.Create(localPlayerId, latest));
            });
            Func<bool> canSubmit = () => CanBeginGameplayAction && CanSubmitGameplayCommand &&
                string.IsNullOrEmpty(characterUseCommandId) && string.IsNullOrEmpty(pendingEffectCommandId) &&
                turnActionPresenter?.IsMainActionSubmissionInFlight != true;
            quickActionViewer.CanSubmit = canSubmit;
            quickActionViewer.RefreshSubmissionAvailability(canSubmit());
            return true;
        }

        private void ClearCharacterUseSelectionPage()
        {
            ClearQuickActionGateViewer();
            characterViewerUseRequest = null; characterViewerRequestIsCurrent = null;
            if (characterViewer != null)
            {
                gameplayInteractionHud?.Frame.ReleasePage(characterViewer.gameObject);
                characterViewer.Dismiss();
            }
            characterUsePageKey = string.Empty;
        }

        private bool ShowCharacterUsePage(CharacterCardPanelViewModel model)
        {
            if (model == null || gameplayInteractionHud == null ||
                actionConfirmationDialog?.IsShowingActionConfirmation == true) return false;
            if (model.UsesEntityLifecycle)
            {
                if (!string.IsNullOrEmpty(model.CurrentUseId))
                {
                    // 首模式仍由现成卡面消费；第二模式由Host自动接续。
                    if (CharacterCardPanelPresenter.UsesOriginalModeViewer(model.CurrentUseSelection))
                    {
                        return OpenCharacterViewer(model);
                    }
                    return model.CurrentUseSelection?.InteractionTypeId == CharacterLifecycleService.SecondModeInteractionTypeId;
                }
                else
                {
                    if (!model.CanUse || !string.IsNullOrEmpty(characterUseCommandId)) return false;
                    SubmitCharacterCardCommand(characterCardPresenter.CreateBeginUseCommand(localPlayerId, model.CoveredCardId),
                        string.Empty, string.Empty);
                    return false;
                }
            }
            if (!model.IsSecondEffectDecision && !model.IsSecondEffectExecution)
            {
                return OpenCharacterViewer(model);
            }
            // 旧全局Pending第二模式不属于当前实体生命周期；恢复层已明确拒绝，不再发布客户端值菜单。
            throw new InvalidOperationException("[character_legacy_lifecycle_not_supported] 旧第二模式页面已退役。");
        }

        private bool OpenCharacterViewer(CharacterCardPanelViewModel model)
        {
            if (actionConfirmationDialog?.IsShowingActionConfirmation == true) return false;
            if (!model.CanUse || !string.IsNullOrEmpty(characterUseCommandId)) return false;
            var selection = model.CurrentUseSelection;
            if (model.UsesEntityLifecycle && !CharacterCardPanelPresenter.UsesOriginalModeViewer(selection)) return false;
            if (model.UsesEntityLifecycle && characterViewer != null && !string.IsNullOrEmpty(characterViewer.CardId) &&
                characterUsePageKey == CharacterUseKey(model) && characterViewerRequestIsCurrent?.Invoke() == true)
            { RefreshCharacterViewerSubmissionAvailability(CanSubmitGameplayCommand); return true; }
            var texture = gameplayInteractionHud.DialogRegistry.CardVisualCatalog.GetCharacterFront(model.ResolveDefinitionId(model.CoveredCardId));
            if (texture == null) return false;
            if (characterViewer == null) characterViewer = gameplayInteractionHud.DialogRegistry.InstantiateCardViewer();
            ClearQuickActionGateViewer();
            bool preserveFold = model.UsesEntityLifecycle && GameplayHudFrame.EffectInputSuspended;
            if (model.UsesEntityLifecycle)
            {
                // 替换同一请求的投影前释放旧页面；OpenCharacter 的资料页入口不能把新使用页意外收起。
                gameplayInteractionHud.Frame.ReleasePage(characterViewer.gameObject);
                characterViewer.Dismiss();
            }
            var key = CharacterUseKey(model);
            if (model.UsesEntityLifecycle) characterUsePageKey = key;
            var current = CreateCharacterViewerCurrentGuard(model, key);
            characterViewerUseRequest = selection;
            characterViewerRequestIsCurrent = current;
            characterViewer.BindGameplayText(gameplayInteractionHud.Frame.RenderGameplayText);
            var isSecondMode = selection?.InteractionTypeId == CharacterLifecycleService.SecondModeInteractionTypeId;
            characterViewer.OpenCharacter(model.CoveredCardId, texture, model.CanUseTactic, model.CanUseStrategy,
                gameplayInteractionHud.ExpansionUi.ResolveGameplayText(characterCardPresenter.GetEffectUnavailableReasonText(model, false)),
                gameplayInteractionHud.ExpansionUi.ResolveGameplayText(characterCardPresenter.GetEffectUnavailableReasonText(model, true)), current,
                effect =>
                {
                    using var visibleRead = BeginVisibleRead();
                    using var characterRead = characterCardPresenter?.BeginPresentationRead();
                    if (!current() || !CanSubmitGameplayCommand || !string.IsNullOrEmpty(characterUseCommandId) ||
                        !string.IsNullOrEmpty(pendingEffectCommandId)) return;
                    // 源包 plot 明确映射到工程 Tactic，不能按按钮索引选择。
                    BeginCharacterEffect(effect == CardViewerEffect.Plot
                        ? UseCharacterCardCommandHandler.Tactic : UseCharacterCardCommandHandler.Strategy);
                }, () =>
                {
                    if (isSecondMode && selection.CandidateIds.Contains(CharacterLifecycleService.FinishChoiceId))
                    {
                        RequestDeclineSecondCharacterModeConfirmation(selection, () =>
                        {
                            if (current()) OpenCharacterViewer(model);
                        });
                        return;
                    }
                    if (model.UsesEntityLifecycle && !selection.CandidateIds.Contains(CharacterLifecycleService.CancelChoiceId))
                    {
                        // 消费来源后的返回不能取消用牌或退回快速入口；仍呈现同一请求的原卡面。
                        if (current()) OpenCharacterViewer(model);
                        return;
                    }
                    characterSettlementInProgress = false;
                    characterUsePageKey = string.Empty;
                    // CardViewer 的取消/返回是明确取消；HUD 收起仅隐藏，不触发此回调。
                    if (model.UsesEntityLifecycle && selection.CandidateIds.Contains(CharacterLifecycleService.CancelChoiceId))
                        characterAbilityInteraction.TrySubmitUseSelection(selection, CharacterLifecycleService.CancelChoiceId);
                });
            if (isSecondMode) characterViewer.SetCancelButtonText(characterViewer.DeclineSecondModeButtonText);
            characterViewer.CanSubmit = () => CanSubmitGameplayCommand && string.IsNullOrEmpty(characterUseCommandId) &&
                string.IsNullOrEmpty(pendingEffectCommandId);
            RefreshCharacterViewerSubmissionAvailability(CanSubmitGameplayCommand);
            if (model.UsesEntityLifecycle)
            {
                gameplayInteractionHud.Frame.ShowPage(characterViewer.gameObject, true);
                if (preserveFold) gameplayInteractionHud.Frame.SuspendEffectForInformation();
            }
            return true;
        }

        private bool OpenCharacterModeChoiceViewer(InteractionRequestProjection request)
        {
            if (request == null || gameplayInteractionHud == null ||
                actionConfirmationDialog?.IsShowingActionConfirmation == true) return false;
            var visible = VisibleSaleState();
            var state = UiReadState();
            if (visible == null || state == null) return false;
            var cardRef = request.PromptParameters?.Properties.Find(entry => entry.Name == "cardInstanceId")?.Value;
            var cardId = cardRef?.Kind == NormalizedValueKind.StableReference
                ? cardRef.ReferenceId
                : cardRef?.Kind == NormalizedValueKind.String ? cardRef.StringValue : string.Empty;
            var cardItem = string.IsNullOrEmpty(cardId) ? null : visible.ItemZones?.Items.Find(item => item.ItemId == cardId);
            if (cardItem == null) return false;
            var texture = gameplayInteractionHud.DialogRegistry.CardVisualCatalog.GetCharacterFront(cardItem.DefinitionId);
            if (texture == null) return false;
            if (characterViewer == null) characterViewer = gameplayInteractionHud.DialogRegistry.InstantiateCardViewer();
            ClearQuickActionGateViewer();
            var preserveFold = GameplayHudFrame.EffectInputSuspended;
            var expectedGameId = state.GameId;
            var expectedPlayerId = localPlayerId;
            var expectedId = request.InteractionId;
            var expectedRevision = request.StateRevision;
            var expectedSetId = request.CandidateSetId;
            var expectedSetVersion = request.CandidateSetVersion;
            Func<bool> current = () =>
            {
                var currentState = UiReadState();
                var currentVisible = VisibleSaleState();
                if (session == null || currentState == null || currentVisible == null ||
                    currentState.GameId != expectedGameId || localPlayerId != expectedPlayerId)
                    return false;
                var active = currentVisible.Interactions.Find(value => value.InteractionId == expectedId);
                return active != null && active.Status == "open" && active.AnsweringPlayerId == expectedPlayerId &&
                       active.StateRevision == expectedRevision && active.CandidateSetId == expectedSetId &&
                       active.CandidateSetVersion == expectedSetVersion;
            };
            if (characterViewer != null && !string.IsNullOrEmpty(characterViewer.CardId) &&
                characterViewerUseRequest != null && characterViewerUseRequest.InteractionId == request.InteractionId &&
                characterViewerUseRequest.StateRevision == request.StateRevision &&
                characterViewerUseRequest.CandidateSetId == request.CandidateSetId &&
                characterViewerUseRequest.CandidateSetVersion == request.CandidateSetVersion &&
                characterViewerRequestIsCurrent?.Invoke() == true)
            {
                RefreshCharacterViewerSubmissionAvailability(CanSubmitGameplayCommand);
                return true;
            }
            gameplayInteractionHud.Frame.ReleasePage(characterViewer.gameObject);
            characterViewer.Dismiss();
            characterUsePageKey = "choice_mode:" + request.InteractionId + ":" + request.StateRevision + ":" +
                request.CandidateSetId + ":" + request.CandidateSetVersion;
            characterViewerUseRequest = request;
            characterViewerRequestIsCurrent = current;
            characterViewer.BindGameplayText(gameplayInteractionHud.Frame.RenderGameplayText);
            bool canTactic = request.CandidateIds != null && request.CandidateIds.Contains(CharacterEffectModes.Tactic);
            bool canStrategy = request.CandidateIds != null && request.CandidateIds.Contains(CharacterEffectModes.Strategy);
            var unavailableDoc = gameplayInteractionHud.ExpansionUi.ResolveGameplayText(
                new GameplayTextRef("core:legacy.character.unavailable.cannot_activate"));
            characterViewer.OpenCharacter(cardId, texture, canTactic, canStrategy,
                canTactic ? null : unavailableDoc,
                canStrategy ? null : unavailableDoc,
                current,
                effect =>
                {
                    using var visibleRead = BeginVisibleRead();
                    if (!current() || !CanSubmitGameplayCommand || !string.IsNullOrEmpty(characterUseCommandId) ||
                        !string.IsNullOrEmpty(pendingEffectCommandId)) return;
                    var mode = effect == CardViewerEffect.Plot ? CharacterEffectModes.Tactic : CharacterEffectModes.Strategy;
                    characterAbilityInteraction.TrySubmitUseSelection(request, mode);
                }, () =>
                {
                    if (request.AllowDecline)
                    {
                        characterUsePageKey = string.Empty;
                        characterAbilityInteraction.TryDeclineUseSelection(request);
                        return;
                    }
                    if (current()) OpenCharacterModeChoiceViewer(request);
                });
            characterViewer.CanSubmit = () => CanSubmitGameplayCommand && string.IsNullOrEmpty(characterUseCommandId) &&
                string.IsNullOrEmpty(pendingEffectCommandId);
            RefreshCharacterViewerSubmissionAvailability(CanSubmitGameplayCommand);
            gameplayInteractionHud.Frame.ShowPage(characterViewer.gameObject, true);
            if (preserveFold) gameplayInteractionHud.Frame.SuspendEffectForInformation();
            return true;
        }

        private void RequestDeclineSecondCharacterModeConfirmation(InteractionRequestProjection selection, Action onCancel)
        {
            if (selection == null || actionConfirmationDialog == null)
            {
                onCancel?.Invoke();
                return;
            }

            var copy = actionConfirmationDialog.Copy;
            actionConfirmationDialog.ShowActionConfirmation(
                copy.ActionConfirmationTitle,
                copy.ConfirmDeclineSecondCharacterModeMessage,
                () => CanSubmitGameplayCommand &&
                      string.IsNullOrEmpty(characterUseCommandId) &&
                      string.IsNullOrEmpty(pendingEffectCommandId) &&
                      GetVisibleInteractionRequests()?.Any(value =>
                          value.InteractionId == selection.InteractionId &&
                          value.StateRevision == selection.StateRevision &&
                          value.CandidateSetId == selection.CandidateSetId &&
                          value.CandidateSetVersion == selection.CandidateSetVersion &&
                          value.Status == "open" &&
                          value.AnsweringPlayerId == localPlayerId &&
                          value.CandidateIds.Contains(CharacterLifecycleService.FinishChoiceId)) == true,
                () =>
                {
                    characterSettlementInProgress = false;
                    characterUsePageKey = string.Empty;
                    characterAbilityInteraction.TrySubmitUseSelection(selection, CharacterLifecycleService.FinishChoiceId);
                },
                onCancel);
        }

        private Func<bool> CreateCharacterViewerCurrentGuard(CharacterCardPanelViewModel model, string key)
        {
            var simulated = commandSubmission?.UsesNetworkProjection == true;
            var owner = session; var state = simulated ? commandSubmission.PublishedState : session?.State; var visible = VisibleSaleState();
            var player = localPlayerId; var game = state?.GameId; var content = state?.ContentPackHash;
            var revision = UiReadState()?.EffectRuntime?.StateRevision ?? 0;
            var snapshotCurrent = !simulated && model.UsesEntityLifecycle && !string.IsNullOrEmpty(model.CurrentUseId) && visible != null
                ? CreateVisibleSnapshotGuard(visible) : null;
            return () =>
            {
                if (snapshotCurrent != null)
                {
                    // 正式用牌的状态由同一绑定版本及实际实例/请求决定；Update不再重建整局投影。
                    if (!snapshotCurrent() || CharacterUseKey(model) != key) return false;
                    var use = state.CharacterUses.LastOrDefault(value => value.ExecutingPlayerId == player && !value.Finished && !value.SelectionCancelled);
                    if (use == null || use.UseId != model.CurrentUseId || use.CardInstanceId != model.CoveredCardId ||
                        !state.ItemZones.Items.Any(item => item.ItemId == use.CardInstanceId && item.ControllerSubject.PlayerId == player)) return false;
                    var request = state.EffectRuntime.InteractionRequests.FirstOrDefault(value => value.AnsweringPlayerId == player &&
                        value.OwnerEffectId == use.OwnerEffectId && value.Status == "open" &&
                        GameStateVisibilityPolicy.IsVisible(value.Visibility, value.AnsweringPlayerId, GameStateViewer.Player(player)) &&
                        (value.InteractionTypeId == CharacterLifecycleService.ModeInteractionTypeId ||
                         value.InteractionTypeId == CharacterLifecycleService.OrderInteractionTypeId ||
                         value.InteractionTypeId == CharacterLifecycleService.SecondModeInteractionTypeId));
                    var boundSelection = model.CurrentUseSelection;
                    return boundSelection == null ? request == null : request != null && request.GetStableInteractionId() == boundSelection.InteractionId &&
                        request.StateRevision == boundSelection.StateRevision && request.CandidateSetId == boundSelection.CandidateSetId && request.CandidateSetVersion == boundSelection.CandidateSetVersion &&
                        request.InteractionTypeId == boundSelection.InteractionTypeId && request.OwnerEffectId == boundSelection.OwnerEffectId &&
                        request.CandidateIds.SequenceEqual(boundSelection.CandidateIds);
                }
                var currentState = simulated ? commandSubmission?.PublishedState : session?.State;
                if (owner == null || !ReferenceEquals(session, owner) || !ReferenceEquals(currentState, state) ||
                    localPlayerId != player || currentState?.GameId != game || currentState?.ContentPackHash != content) return false;
                var read = UiReadState();
                if (read == null || (read.EffectRuntime?.StateRevision ?? 0) != revision) return false;
                if (!simulated)
                    return CharacterUseKey(characterCardPresenter.BuildProjectedView(read, player, VisibleSaleState())) == key;
                var current = VisibleSaleState();
                if (current == null || !ReferenceEquals(current, visible)) return false;
                var bound = model.CurrentUseSelection;
                if (bound != null)
                {
                    var request = current.Interactions.Find(value => value.InteractionId == bound.InteractionId);
                    if (request == null || request.Status != "open" || request.AnsweringPlayerId != player ||
                        !YC.Domain.State.GameStateVisibilityPolicy.IsVisible(request.Visibility, request.AnsweringPlayerId,
                            YC.Domain.State.GameStateViewer.Player(player)) ||
                        request.StateRevision != bound.StateRevision || request.CandidateSetId != bound.CandidateSetId ||
                        request.CandidateSetVersion != bound.CandidateSetVersion) return false;
                }
                return CharacterUseKey(model) == key;
            };
        }

        private void RefreshCharacterViewerSubmissionAvailability(bool allowed)
        {
            if (characterViewer != null && characterViewer.Mode == CardViewerMode.UseCharacter)
            {
                characterViewer.RefreshSubmissionAvailability(allowed && string.IsNullOrEmpty(characterUseCommandId) &&
                    string.IsNullOrEmpty(pendingEffectCommandId));
                characterViewer.CancelButton.interactable = allowed && (characterViewerUseRequest == null ||
                    characterViewerUseRequest.CandidateIds.Contains(CharacterLifecycleService.CancelChoiceId) ||
                    (characterViewerUseRequest.InteractionTypeId == CharacterLifecycleService.SecondModeInteractionTypeId &&
                     characterViewerUseRequest.CandidateIds.Contains(CharacterLifecycleService.FinishChoiceId)) ||
                    (characterViewerUseRequest.InteractionTypeId == YC.Domain.Effects.LuaDomainEffectTypeIds.CharacterCardModeInteraction &&
                     characterViewerUseRequest.AllowDecline));
                characterViewer.CancelButton.GetComponent<UiTextureButtonState>()?.Refresh();
            }
            if (quickActionViewer != null && quickActionViewer.IsShowing && quickActionViewer.Mode == CardViewerMode.UseQuickAction)
            {
                quickActionViewer.RefreshSubmissionAvailability(allowed && CanBeginGameplayAction &&
                    string.IsNullOrEmpty(characterUseCommandId) && string.IsNullOrEmpty(pendingEffectCommandId) &&
                    turnActionPresenter?.IsMainActionSubmissionInFlight != true);
            }
        }

        private bool IsCharacterViewerUseRequest(InteractionRequestProjection request) =>
            request != null && characterViewerUseRequest != null && characterViewer != null &&
            characterViewer.Mode == CardViewerMode.UseCharacter && !string.IsNullOrEmpty(characterViewer.CardId) &&
            characterViewerRequestIsCurrent?.Invoke() == true && request.InteractionId == characterViewerUseRequest.InteractionId &&
            request.Status == "open" && request.VisibleToViewer && request.AnsweringPlayerId == localPlayerId &&
            request.InteractionTypeId == characterViewerUseRequest.InteractionTypeId &&
            request.StateRevision == characterViewerUseRequest.StateRevision &&
            request.CandidateSetId == characterViewerUseRequest.CandidateSetId &&
            request.CandidateSetVersion == characterViewerUseRequest.CandidateSetVersion;

        private bool FinishCharacterUseButtonClicked()
        {
            var view = characterCardPresenter == null || session == null
                ? null
                : characterCardPresenter.BuildProjectedView(UiReadState(), localPlayerId, VisibleSaleState());
            if (view == null || !view.IsSecondEffectDecision)
            {
                return false;
            }

            if (view.UsesEntityLifecycle)
                return characterAbilityInteraction.TrySubmitUseSelection(view.CurrentUseSelection, CharacterLifecycleService.FinishChoiceId);

            automaticSecondEffectMode = string.Empty;
            SubmitSecondEffectDecision(false);
            return true;
        }

        private void OnCharacterStrategyClicked()
        {
            BeginCharacterEffect(UseCharacterCardCommandHandler.Strategy);
        }

        private void OnCharacterTacticClicked()
        {
            BeginCharacterEffect(UseCharacterCardCommandHandler.Tactic);
        }

        private void BeginCharacterEffect(string effectMode)
        {
            using var visibleRead = BeginVisibleRead();
            using var characterRead = characterCardPresenter?.BeginPresentationRead();
            if (!string.IsNullOrEmpty(characterUseCommandId)) return;
            var view = characterCardPresenter == null
                ? null
                : characterCardPresenter.BuildProjectedView(UiReadState(), localPlayerId, VisibleSaleState());
            var useStrategy = effectMode == UseCharacterCardCommandHandler.Strategy;
            var canUse = view != null && (useStrategy ? view.CanUseStrategy : view.CanUseTactic);
            if (!canUse)
            {
                SetPrompt(new GameplayTextRef(view == null ? "core:legacy.character.unavailable.not_initialized" : "core:legacy.character.unavailable.cannot_activate"));
                return;
            }

            if (view.UsesEntityLifecycle && string.IsNullOrEmpty(view.CurrentUseId))
            {
                ShowCharacterUsePage(view);
                return;
            }
            if (view.IsSecondEffectDecision && !view.UsesEntityLifecycle)
            {
                ContinueWithSecondEffect(effectMode);
                return;
            }

            characterSettlementInProgress = true;
            characterUsePageKey = string.Empty;
            var effect = useStrategy ? view.StrategyEffect : view.TacticEffect;
            if (characterCardEffectInteraction != null &&
                characterCardEffectInteraction.TryBeginEffect(effectMode, effect))
            {
                return;
            }

            SetPrompt(new GameplayTextRef("core:legacy.character.unavailable.effect_not_registered"));
        }
    }
}
