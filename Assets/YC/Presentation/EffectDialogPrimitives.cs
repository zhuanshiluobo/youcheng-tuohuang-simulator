using System;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;
using UnityEngine.UI;
using YC.Domain.Interactions;
using YC.Domain.Presentation;

namespace YC.Presentation
{
    internal sealed class EffectDialogOption
    {
        public EffectDialogOption(string label, Action select, bool enabled = true)
        {
            Label = label ?? string.Empty;
            Select = select;
            Enabled = enabled;
        }

        public string Label { get; private set; }

        public Action Select { get; private set; }

        public bool Enabled { get; private set; }

        public string StableId;
        public string RequestId;
        public int Revision;
        public Func<bool> IsCurrent;
        public bool ExecuteImmediately;
        public string SourceLabel;
        public string DescriptionLabel;
        public GameplayTextDocument LabelDocument;
        public GameplayTextDocument DescriptionDocument;
    }

    internal sealed class EffectDialogSelectionSpec
    {
        public InteractionRequestProjection Request;
        public GameplayTextDocument PromptDocument;
        public Func<GameplayTextRef, GameplayTextDocument> ResolveText;
        public Action<Component, GameplayTextDocument, bool> RenderText;
        public Func<string, GameplayTextDocument> SourceDocument;
        public Func<string, GameplayTextDocument> OptionDocument;
        public Func<string> CompatibilityPrompt;
        public IReadOnlyCollection<string> SelectedIds;
        public Func<string, string> Label;
        public Func<string, string> SourceLabel;
        public Func<string, string> DescriptionLabel;
        public Func<string, Sprite> CardSprite;
        public Func<string, string> ResolveCardDefinition;
        public Func<string, string> ResolveCardFace;
        public Action<string> Inspect;
        public bool InspectGameBoxCharacter;
        public Func<string, Texture2D> CharacterBack;
        public Action<string> Select;
        public Action Confirm;
        public Action Cancel;
        public Func<bool> IsCurrent;
        public Func<string, bool> CanSelect;
        public string OptionNamePrefix;
        public string ConfirmLabel;
        public string CancelLabel;
        public bool IsEffectPage = true;
        public bool IsCardSelection;
        public string CardPickerHint;
        public bool AllowStageFolding;
        public bool ReadOnly;
        public bool ExecuteImmediately;
        public bool CloseOnBackgroundClick;
        public PlayerSelectionConfig Players;
        public Action<IReadOnlyList<int>> PlayerSelectionChanged;
        internal Action RefreshSelection;

        internal static bool IsExecutionChoice(InteractionRequestProjection request) =>
            request != null && request.AnswerSchema == "candidate_id" && request.MinSelections == 1 && request.MaxSelections == 1 &&
            (request.InteractionTypeId == "effect.choice.execute" ||
             request.PromptParameters?.Properties.Find(value => value.Name == "choiceIntent")?.Value?.StringValue == "choice_execute");

        internal static bool IsInfluenceMapTarget(string promptKey) =>
            promptKey == "effect.influence.remove.choose_target" || promptKey == "effect.influence.replace.choose_target" ||
            promptKey == "effect.influence.place.choose_target" || promptKey == "effect.influence.move.choose_target" ||
            promptKey == "effect.influence.replace.target" ||
            promptKey == "character.liskarm.tactic.choose_target" || promptKey == "character.texas.tactic.choose_removal";

        internal static bool IsInfluenceMapTarget(InteractionRequestProjection request) => request != null &&
            (IsInfluenceSelection(request, "remove") || IsInfluenceSelection(request, "replace") ||
             IsInfluenceMapTarget(request.PromptKey) || request.InteractionTypeId == "effect.influence.replace.target" || request.InteractionTypeId == "effect.influence.remove.target" ||
             request.InteractionTypeId == "effect.influence.place.target" || request.InteractionTypeId == "effect.influence.move.target");

        internal static bool IsInfluenceSelection(InteractionRequestProjection request) =>
            IsInfluenceSelection(request, "remove") || IsInfluenceSelection(request, "replace") || IsInfluenceSelection(request, "move");

        internal static bool IsInfluenceSelection(InteractionRequestProjection request, string operation) =>
            request?.PromptParameters?.Properties.Find(p => p.Name == "interactionSemantic")?.Value?.StringValue == YC.Domain.Effects.InfluenceSelectionFlow.InteractionSemantic &&
            request.PromptParameters.Properties.Find(p => p.Name == "influenceOperation")?.Value?.StringValue == operation &&
            request.PromptParameters.Properties.Find(p => p.Name == "selectionApiVersion")?.Value?.IntegerValue == 3 &&
            request.PromptParameters.Properties.Find(p => p.Name == "ownerEffectTypeId")?.Value?.StringValue == "effect.influence." + operation;

        internal static bool IsInfluenceMapArray(InteractionRequestProjection request) =>
            request?.AnswerSchema == "candidate_id_array" && IsInfluenceMapTarget(request);

        internal bool IsRewardCardSelection => Request?.InteractionTypeId == YC.Domain.Influence.RewardAcquisitionFlow.InteractionTypeId;

        internal bool ShouldUseCardPicker() => IsCardSelection || IsRewardCardSelection;

        internal void BindCardSemantics(CardVisualCatalog cards)
        {
            if (ResolveCardDefinition == null) ResolveCardDefinition = id =>
            {
                var declared = GameplayExpansionUi.CandidateDefinition(Request, id);
                return string.IsNullOrEmpty(declared) ? id : declared;
            };
            if (ResolveCardFace == null) ResolveCardFace = id => GameplayExpansionUi.CandidateFace(Request, id);
            if (IsCardSelection || ExecuteImmediately || Request?.VisibleToViewer != true ||
                Request.CandidateIds == null || Request.CandidateIds.Count == 0) return;
            if (Request.InteractionTypeId == "effect.choice.execute" ||
                Request.PromptParameters?.Properties.Find(value => value.Name == "choiceIntent")?.Value?.StringValue == "choice_execute") return;
            IsCardSelection = Request.CandidateIds.All(id => !string.IsNullOrEmpty(id) && cards.IsCardDefinition(ResolveCardDefinition(id)));
        }

        internal GameplayTextDocument ResolvePromptDocument()
        {
            return EffectDialogTextDocuments.ResolvePrompt(Request, ResolveText);
        }

        internal GameplayTextDocument ResolveOptionDocument(string candidateId)
        {
            if (Request?.CandidateIds?.Contains(candidateId) == true && OptionDocument != null) return OptionDocument(candidateId);
            if (ResolveText == null || Request?.CandidateIds?.Contains(candidateId) != true) return null;
            var option = Request.Presentation?.Options.Find(value => value.CandidateId == candidateId);
            if (option == null) return null;
            var references = new List<GameplayTextRef>();
            if (option.Label != null) references.Add(option.Label);
            if (option.Description != null) references.Add(option.Description);
            return GameplayExpansionUi.ResolveEnterpriseDetails(references, ResolveText);
        }
    }

    internal static class EffectDialogTextDocuments
    {
        internal static GameplayTextDocument ResolvePrompt(InteractionRequestProjection request,
            Func<GameplayTextRef, GameplayTextDocument> resolve)
        {
            if (resolve == null || request?.Presentation == null) return null;
            var prompt = request.Presentation.Prompt;
            var progress = request.Presentation.Progress;
            if (prompt == null) return progress == null ? null : resolve(progress);
            if (progress == null) return resolve(prompt);
            return GameplayExpansionUi.ResolveEnterpriseDetails(new[] { prompt, progress }, resolve);
        }
    }

    internal sealed class ResourceAllocationSpec
    {
        public string InteractionId;
        public InteractionRequestProjection Request;
        public GameplayTextDocument PromptDocument;
        public IReadOnlyList<string> RowIds;
        public Func<GameplayTextRef, GameplayTextDocument> ResolveText;
        public Action<Component, GameplayTextDocument, bool> RenderText;
        public string Title = string.Empty;
        public string Description = string.Empty;
        public IReadOnlyList<string> Labels;
        public IReadOnlyList<bool> VisibleRows;
        public IReadOnlyList<int> Maximums;
        public IReadOnlyList<int> UnitPrices;
        public int ExactTotal = -1;
        public int MinimumTotal;
        public int MaximumTotal = -1;
        public bool ExclusiveChoice;
        public bool ShowInventoryPreview = true;
        public bool HideResourceIdentity;
        public string CountLimitFormat;
        public string LabelNamePrefix = "Resource Label ";
        public string DecreaseNamePrefix = "Decrease ";
        public string ValueNamePrefix = "Value ";
        public string IncreaseNamePrefix = "Increase ";
        public string ConfirmName = "Confirm";
        public string ConfirmLabel = "确认结算";
        public string CancelName = "Skip";
        public string CancelLabel = "跳过";
        public string CancelDraftLabel;
        public string SummaryName = string.Empty;
        public float RowStartY = -168f;
        public float RowSpacing = 68f;
        public float LabelWidth = 280f;
        public float LabelHeight = 46f;
        public float LabelX = 175f;
        public float DecreaseX = 366f;
        public float ValueX = 432f;
        public float IncreaseX = 498f;
        public Func<int, string, int, string> FormatRowLabel;
        public Func<IReadOnlyList<int>, string> FormatSummary;
        public Action<IReadOnlyList<int>> Confirm;
        public Action Cancel;
        public bool CloseBeforeConfirm;
        public bool CloseBeforeCancel;
        public IReadOnlyList<int> InitialValues;
        public Action<IReadOnlyList<int>> DraftChanged;
        public Func<bool> IsCurrent;
        public Func<bool> CanConfirm;
        public Func<bool> CanEdit;
        public Func<bool> CanCancel;
        // API-38仅有序草稿使用；成功后再更新控件镜像，拒绝时不截断为另一合法值。
        public Func<int, int, bool> TrySetAmount;
        public Func<IReadOnlyList<int>, bool> IsValidAllocation;
        public Action<bool> DraftValidityChanged;
        internal GameplayTextDocument ResolvePromptDocument() => PromptDocument ?? EffectDialogTextDocuments.ResolvePrompt(Request, ResolveText);
        internal GameplayTextDocument ResolveRowDocument(int index)
        {
            if (ResolveText == null || RowIds == null || index < 0 || index >= RowIds.Count) return null;
            var rowId = RowIds[index];
            var reference = Request?.Presentation?.QuantityRows.Find(value => value.RowId == rowId)?.Label;
            return reference == null ? null : ResolveText(reference);
        }
        public bool IsTotalAllowed(long total) => total >= MinimumTotal &&
            (ExactTotal < 0 || total == ExactTotal) && (MaximumTotal < 0 || total <= MaximumTotal);
        public bool CanIncreaseTotal(long total, int currentRowAmount) =>
            (ExactTotal < 0 || (ExclusiveChoice ? (long)currentRowAmount + 1 : total + 1) <= ExactTotal) &&
            (MaximumTotal < 0 || (ExclusiveChoice ? (long)currentRowAmount + 1 : total + 1) <= MaximumTotal);
    }

    /// <summary>运行时效果弹窗共享的无领域语义 UI 壳层。</summary>
    internal sealed class EffectDialogShell
    {
        // 游戏内效果弹窗统一位于设置/日志按钮（120）之下、其余常驻游戏 UI 之上。
        internal const int SortingOrder = GameplayUiLayers.Page;

        private readonly GameplayDialogRegistry registry;
        private EffectDialogShellView view;
        private EffectDialogShellView optionView, pickerView;
        private bool presented;
        private CardViewer cardViewer;
        private float savedScrollPosition = 1f;
        private bool openingDetails;
        private object selectionBinding;
        internal bool IsVisible => view != null && view.gameObject.activeInHierarchy;
        internal bool OwnsPage(GameObject page) => !openingDetails && view != null && view.gameObject == page;

        internal float ScrollPosition => view == null ? savedScrollPosition : view.ScrollPosition;

        internal void RestoreScroll(float value)
        {
            if (view == null) return;
            savedScrollPosition = Mathf.Clamp01(value);
            view.RestoreScrollPosition(savedScrollPosition);
        }

        internal EffectDialogShell(GameplayDialogRegistry configuredRegistry)
        {
            registry = configuredRegistry ?? throw new ArgumentNullException(nameof(configuredRegistry));
        }

        public bool IsShowing
        {
            get { return view != null && presented; }
        }

        public RectTransform PreparePage(
            RectTransform canvas,
            string overlayName,
            string panelName,
            Vector2 size,
            Vector2 position,
            bool blockBackgroundInput = false, bool effectPage = true, bool informationPage = false,
            bool cardPicker = false)
        {
            Hide();
            if (canvas == null)
            {
                return null;
            }

            if (registry == null)
            {
                throw new InvalidOperationException("EffectDialogShell 缺少显式 GameplayDialogRegistry 注入。");
            }

            view = cardPicker ? pickerView : optionView;
            if (view == null)
            {
                view = registry.InstantiateEffectDialogShell(canvas, effectPage, !informationPage, cardPicker);
                if (cardPicker) pickerView = view; else optionView = view;
            }
            else if (GameplayHudFrame.Active != null)
            {
                if (effectPage) GameplayHudFrame.Active.ShowPage(view.gameObject, true);
                else if (informationPage) GameplayHudFrame.Active.ShowPage(view.gameObject, false);
                else GameplayHudFrame.Active.ShowStagePage(view.gameObject);
            }
            else view.gameObject.SetActive(true);
            if (view == null)
            {
                return null;
            }

            if (!view.TryValidateConfiguration(out var reason))
            {
                var invalidView = view;
                view = null;
                DestroyView(invalidView);
                throw new InvalidOperationException(reason);
            }

            view.PrepareForUse(overlayName, panelName, size, position, blockBackgroundInput);
            presented = true;
            return view.ExpandedContent;
        }

        public void Hide()
        {
            selectionBinding = null;
            if (cardViewer != null) cardViewer.Dismiss();
            if (view == null)
            {
                return;
            }

            var releasedView = view;
            savedScrollPosition = releasedView.ScrollPosition;
            presented = false;
            releasedView.ClearDynamicContent();
            releasedView.gameObject.SetActive(false);
            GameplayHudFrame.Active?.ReleasePage(releasedView.gameObject);
            GameplayHudFrame.Active?.ReleaseStagePage(releasedView.gameObject);
        }

        internal void SuspendForMapInteraction(string message)
        {
            var frame = GameplayHudFrame.Active;
            if (frame == null || view == null) return;
            frame.SetInteractionMessage(message);
            frame.SuspendEffectForMapInteraction();
        }

        private static void DestroyView(EffectDialogShellView target)
        {
            if (target == null)
            {
                return;
            }

            target.gameObject.SetActive(false);
            GameplayHudFrame.Active?.ReleaseStagePage(target.gameObject);
            if (UnityEngine.Application.isPlaying)
            {
                UnityEngine.Object.Destroy(target.gameObject);
            }
            else
            {
                UnityEngine.Object.DestroyImmediate(target.gameObject);
            }
        }

        public static RectTransform AddOptionScroll(
            RectTransform panel,
            string name,
            float bottom,
            float top)
        {
            var shellView = ResolveView(panel);
            return shellView.ConfigureOptionScroll(name, bottom, top);
        }

        public void AddOptions(
            RectTransform content,
            IReadOnlyList<EffectDialogOption> options,
            string buttonNamePrefix,
            Action beforeSelect,
            Action<Component, GameplayTextDocument, bool> renderText = null)
        {
            if (content == null || options == null)
            {
                return;
            }

            if (options.Any(option => option != null && !option.ExecuteImmediately))
                throw new InvalidOperationException("[ordinary_option_row_retired] 非卡牌业务必须提供真实逻辑执行分支。");

            for (var i = 0; i < options.Count; i++)
            {
                var option = options[i];
                if (option == null) continue;
                var effectRow = ResolveView(content).CreateEffectRow();
                effectRow.BeginInputRead = () => registry.BeginInputRead?.Invoke();
                effectRow.gameObject.name = buttonNamePrefix + i;
                if (!string.IsNullOrEmpty(option.StableId))
                    YC.PlayerJourney.PlayerAutomationId.Attach(effectRow.StatusButton.gameObject, option.StableId);
                var executionInvoked = false;
                effectRow.Bind(new UiEffectRowView.Binding
                {
                    StableItemId = option.StableId,
                    RequestId = option.RequestId,
                    Revision = option.Revision,
                    RowMode = UiEffectRowView.Mode.ChoiceExecute,
                    RightStatus = UiEffectRowView.Status.Use,
                    Enabled = option.Enabled,
                    Title = option.Label,
                    Description = option.DescriptionLabel,
                    Source = option.SourceLabel
                }, (_, __) => effectRow != null && effectRow.gameObject.activeInHierarchy &&
                    !GameplayHudFrame.EffectInputSuspended && (option.IsCurrent == null || option.IsCurrent()), null,
                _ => { if (executionInvoked) return; executionInvoked = true; beforeSelect?.Invoke(); option.Select?.Invoke(); });
                if (option.LabelDocument != null)
                    RenderEffectRowDocument(effectRow.TitleText, option.LabelDocument, renderText);
                if (option.DescriptionDocument != null)
                    RenderEffectRowDocument(effectRow.DescriptionText, option.DescriptionDocument, renderText);

            }
        }

        public void AddCardActions(RectTransform panel, InteractionRequestProjection request, string itemId,
            Sprite sprite, string itemLabel, IReadOnlyList<EffectDialogOption> actions, Func<bool> isCurrent)
        {
            var binding = selectionBinding = new object();
            var shellView = ResolveView(panel);
            bool Current() => ReferenceEquals(selectionBinding, binding) && view == shellView &&
                shellView.gameObject.activeInHierarchy && (isCurrent == null || isCurrent());
            shellView.ConfigureSelectionMode(true);
            shellView.ResourceSummaryText.gameObject.SetActive(false);
            shellView.ConfigureCardScroll(shellView.LayoutProfile.SelectionCardSize, shellView.LayoutProfile.SelectionMinimumCardWidth);
            var card = shellView.CreateFacilityCard();
            card.gameObject.name = "Card Action Subject";
            CardArtworkView.Set(card.CardImage, sprite);
            card.CardImage.color = sprite == null ? Color.clear : Color.white;
            card.FallbackLabel.text = itemLabel;
            card.FallbackLabel.gameObject.SetActive(sprite == null);
            if (sprite == null) Debug.LogWarning("[card_action_artwork_missing] request=" + request.InteractionId + " item=" + itemId);
            if (card.SelectionImage != null) card.SelectionImage.enabled = false;
            else card.Outline.enabled = false;
            card.SetSelectionEffect(false, false, false);
            card.Button.onClick.RemoveAllListeners();
            card.Button.interactable = true;
            card.ConfigureSingleClickInspection(() =>
            {
                if (!Current() || sprite == null) return;
                openingDetails = true;
                try { CardImagePreviewUtility.Open(ref cardViewer, shellView.transform.parent, sprite); }
                finally { openingDetails = false; }
                cardViewer?.SetReturn(() =>
                {
                    if (isCurrent != null && !isCurrent()) Hide();
                    else GameplayHudFrame.Active?.ResumeEffectPage();
                }, () => ReferenceEquals(selectionBinding, binding) && (isCurrent == null || isCurrent()));
            }, Current);
            var submitted = false;
            for (var i = 0; i < actions.Count; i++)
            {
                var option = actions[i];
                var button = CreateButton(panel, "Card Action " + option.StableId, option.Label, 18, i == 0);
                YC.PlayerJourney.PlayerAutomationId.Attach(button.gameObject, option.StableId);
                button.interactable = option.Enabled;
                button.onClick.AddListener(() =>
                {
                    using var inputRead = registry.BeginInputRead?.Invoke();
                    if (submitted || !Current() || !button.IsInteractable() || option.IsCurrent != null && !option.IsCurrent()) return;
                    submitted = true;
                    option.Select?.Invoke();
                });
            }
        }

        public void AddEnterpriseBoardArtwork(RectTransform panel, GameBoxEnterpriseBoardItemView template,
            IReadOnlyList<string> ids, IReadOnlyList<Sprite> sprites, string hint, Func<bool> isCurrent, Action close)
        {
            var binding = selectionBinding = new object();
            var shellView = ResolveView(panel);
            var profile = shellView.LayoutProfile;
            shellView.ConfigureSelectionMode(true, hint);
            shellView.ResourceSummaryText.gameObject.SetActive(false);
            shellView.ConfigureEnterpriseBoardScroll(profile.SelectionCardSize, profile.SelectionMinimumCardWidth, template);
            bool Current() => view == shellView && ReferenceEquals(selectionBinding, binding) &&
                (isCurrent == null || isCurrent());
            shellView.ConfigureBackgroundDismiss(() => { if (Current()) close?.Invoke(); });
            for (int i = 0; i < ids.Count; i++)
            {
                var id = ids[i];
                var sprite = sprites[i];
                var item = shellView.CreateEnterpriseBoardItem(template);
                void Inspect()
                {
                    if (!Current() || !shellView.gameObject.activeInHierarchy || sprite == null) return;
                    var savedScroll = shellView.ScrollPosition;
                    openingDetails = true;
                    try
                    {
                        if (cardViewer == null) cardViewer = registry.InstantiateCardViewer(shellView.transform.parent as RectTransform);
                        cardViewer.OpenInspect(sprite, () =>
                        {
                            if (!Current()) { Hide(); return; }
                            if (GameplayHudFrame.Active != null) GameplayHudFrame.Active.ShowPage(shellView.gameObject, false);
                            else shellView.gameObject.SetActive(true);
                            shellView.RestoreScrollPosition(savedScroll);
                            UnityEngine.EventSystems.EventSystem.current?.SetSelectedGameObject(item.gameObject);
                        }, Current);
                    }
                    finally { openingDetails = false; }
                }
                item.Bind(id, sprite, Inspect, Current);
            }
        }

        public void AddSelection(RectTransform panel, EffectDialogSelectionSpec spec)
        {
            using var measurement = Workflows.UiRegressionMetrics.Measure("selection.rows");
            var currentBinding = selectionBinding = new object();
            var shellView = ResolveView(panel);
            if (!spec.IsEffectPage && !spec.ReadOnly)
                GameplayHudFrame.Active?.ConfigureStagePageFolding(shellView.gameObject, spec.AllowStageFolding);
            var profile = shellView.LayoutProfile;
            var request = spec.Request;
            var selected = new HashSet<string>(spec.SelectedIds ?? new string[0], StringComparer.Ordinal);
            var candidates = request.CandidateIds ?? new List<string>();
            shellView.ResourceSummaryText.gameObject.SetActive(!spec.ReadOnly && !spec.ExecuteImmediately);
            shellView.ConfigureSelectionMode(spec.ReadOnly, spec.CardPickerHint);
            shellView.ResourceSummaryText.text = string.Format(profile.SelectionSummaryFormat,
                selected.Count, request.MinSelections, request.MaxSelections);
            var cardMode = spec.ShouldUseCardPicker();
            if (!cardMode && !spec.ExecuteImmediately)
                throw new InvalidOperationException("[ordinary_option_row_retired] 目标选择必须使用正式卡牌、玩家或地图页面；非卡牌业务须提供真实逻辑分支。");
            var content = cardMode
                ? shellView.ConfigureCardScroll(profile.SelectionCardSize, profile.SelectionMinimumCardWidth)
                : shellView.ConfigureOptionScroll("Selection Scroll", profile.OptionsScrollBottomWithBack,
                    profile.OptionsScrollTop);
            bool CanAct() => shellView != null && shellView.gameObject.activeInHierarchy &&
                ReferenceEquals(selectionBinding, currentBinding) &&
                (!spec.IsEffectPage || !GameplayHudFrame.EffectInputSuspended) &&
                (spec.IsCurrent == null || spec.IsCurrent());
            if (spec.ExecuteImmediately)
            {
                if (spec.ReadOnly || cardMode || spec.Players != null || request.MinSelections != 1 || request.MaxSelections != 1)
                    throw new InvalidOperationException("选择执行条目不能替代卡牌、玩家、只读或多选目标页面。");
                var options = new List<EffectDialogOption>();
                foreach (var candidate in candidates.Distinct(StringComparer.Ordinal))
                {
                    if (string.IsNullOrEmpty(candidate)) continue;
                    var id = candidate;
                    var presentation = request.Presentation?.Options.Find(value => value.CandidateId == id);
                    options.Add(new EffectDialogOption(spec.Label?.Invoke(id), () =>
                    {
                        if (CanAct() && (spec.CanSelect == null || spec.CanSelect(id))) spec.Select?.Invoke(id);
                    }, spec.CanSelect == null || spec.CanSelect(id))
                    {
                        StableId = id, RequestId = request.InteractionId, Revision = request.StateRevision,
                        ExecuteImmediately = true, IsCurrent = CanAct,
                        SourceLabel = spec.SourceLabel?.Invoke(id), DescriptionLabel = spec.DescriptionLabel?.Invoke(id),
                        LabelDocument = spec.SourceDocument?.Invoke(id) ?? (presentation?.Label == null ? null : spec.ResolveText?.Invoke(presentation.Label)),
                        DescriptionDocument = spec.OptionDocument?.Invoke(id) ?? (presentation?.Description == null ? null : spec.ResolveText?.Invoke(presentation.Description))
                    });
                }
                AddOptions(content, options, spec.OptionNamePrefix ?? "Selection Option ", null, spec.RenderText);
                if (spec.Cancel != null && request.AllowDecline)
                {
                    var cancel = CreateButton(panel, "Cancel Selection",
                        string.IsNullOrEmpty(spec.CancelLabel) ? profile.SelectionCancelLabel : spec.CancelLabel, 18, false);
                    var closed = false;
                    cancel.onClick.AddListener(() =>
                    { if (closed || !CanAct()) return; closed = true; spec.Cancel(); });
                }
                return;
            }
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var selectionBindings = new List<Action>();
            for (var i = 0; i < candidates.Count; i++)
            {
                var id = candidates[i];
                if (string.IsNullOrEmpty(id) || !seen.Add(id)) continue;
                var label = spec.Label == null ? id : spec.Label(id);
                var card = shellView.CreateFacilityCard();
                card.gameObject.name = (spec.OptionNamePrefix ?? "Selection Card ") + i;
                YC.PlayerJourney.PlayerAutomationId.Attach(card.Button.gameObject, "selection.card." + id);
                var sprite = spec.CardSprite == null ? null : spec.CardSprite(id);
                if (sprite == null && (spec.IsCardSelection || spec.IsRewardCardSelection))
                    Debug.LogWarning((spec.IsRewardCardSelection ? "[reward_card_artwork_missing]" : "[card_artwork_missing]") +
                        " request=" + request.InteractionId + " item=" + id);
                CardArtworkView.Set(card.CardImage, sprite);
                card.CardImage.color = sprite == null ? Color.clear : Color.white;
                card.FallbackLabel.text = label;
                card.FallbackLabel.gameObject.SetActive(sprite == null);
                if (card.SelectionImage != null) card.SelectionImage.enabled = selected.Contains(id);
                else card.Outline.enabled = selected.Contains(id);
                card.SetSelectionEffect(!spec.ReadOnly, spec.CanSelect == null || spec.CanSelect(id), selected.Contains(id));
                selectionBindings.Add(() =>
                {
                    if (card.SelectionImage != null) card.SelectionImage.enabled = selected.Contains(id);
                    else card.Outline.enabled = selected.Contains(id);
                    card.SetSelectionEffect(!spec.ReadOnly, spec.CanSelect == null || spec.CanSelect(id), selected.Contains(id));
                });
                card.Button.onClick.RemoveAllListeners();
                card.PointerInteraction.ConfigureClick(card.Button, null);
                card.PointerInteraction.ConfigureDrag(null, null, null, null);
                card.Button.interactable = spec.ReadOnly ||
                    !spec.ReadOnly && (spec.CanSelect == null || spec.CanSelect(id));
                card.Button.onClick.AddListener(() =>
                {
                    using var inputRead = registry.BeginInputRead?.Invoke();
                    using var input = Workflows.UiRegressionMetrics.Measure("selection.click");
                    if (!spec.ReadOnly && CanAct() && (spec.CanSelect == null || spec.CanSelect(id)))
                        spec.Select?.Invoke(id);
                });
                void OpenDetails()
                {
                        if (CanAct() && spec.Inspect != null) { spec.Inspect(id); return; }
                        if (!CanAct() || sprite == null) return;
                        var gameBoxFaces = spec.ReadOnly && spec.InspectGameBoxCharacter;
                        var back = gameBoxFaces ? spec.CharacterBack?.Invoke(id) : null;
                        if (gameBoxFaces && back == null) return;
                        var savedScroll = shellView.ScrollPosition;
                        openingDetails = true;
                        try
                        {
                            if (cardViewer == null)
                                cardViewer = registry.InstantiateCardViewer(shellView.transform.parent as RectTransform);
                            if (gameBoxFaces) cardViewer.OpenGameBoxCharacter(id, sprite, back);
                            else CardImagePreviewUtility.Open(ref cardViewer, shellView.transform.parent, sprite);
                        }
                        finally { openingDetails = false; }
                        if (cardViewer == null) return;
                        cardViewer.SetReturn(() =>
                        {
                            if (spec.IsCurrent != null && !spec.IsCurrent())
                            {
                                Hide();
                                return;
                            }
                            if (spec.IsEffectPage) GameplayHudFrame.Active?.ResumeEffectPage();
                            else if (shellView != null)
                            {
                                if (spec.ReadOnly) GameplayHudFrame.Active?.ShowPage(shellView.gameObject, false);
                                else GameplayHudFrame.Active?.ShowStagePage(shellView.gameObject);
                                shellView.gameObject.SetActive(true);
                                shellView.RestoreScrollPosition(savedScroll);
                                UnityEngine.EventSystems.EventSystem.current?.SetSelectedGameObject(card.Button.gameObject);
                            }
                        }, () => shellView != null && (spec.IsCurrent == null || spec.IsCurrent()));
                }
                if (spec.ReadOnly) card.ConfigureSingleClickInspection(OpenDetails, CanAct);
                else card.ConfigureInspection(OpenDetails, CanAct);
            }
            if (seen.Count == 0)
                CreateText(content, "Selection Empty", profile.SelectionEmptyText, 18, TextAnchor.MiddleCenter);
            var submitted = false;
            Button confirmSelection = null;
            if (!spec.ReadOnly)
            {
            var confirm = CreateButton(panel, "Confirm Selection",
                string.IsNullOrEmpty(spec.ConfirmLabel) ? profile.SelectionConfirmLabel : spec.ConfirmLabel, 18);
            confirm.interactable = selected.Count >= request.MinSelections && selected.Count <= request.MaxSelections;
            confirmSelection = confirm;
            confirm.onClick.AddListener(() =>
            {
                using var inputRead = registry.BeginInputRead?.Invoke();
                using var click = Workflows.UiRegressionMetrics.Measure("selection.confirm");
                if (submitted || !confirm.IsInteractable() || !CanAct()) return;
                submitted = true;
                spec.Confirm?.Invoke();
            });
            }
            spec.RefreshSelection = () =>
            {
                if (!ReferenceEquals(selectionBinding, currentBinding) || view != shellView || !shellView.gameObject.activeInHierarchy) return;
                using var update = Workflows.UiRegressionMetrics.Measure("selection.update");
                selected.Clear();
                if (spec.SelectedIds != null) selected.UnionWith(spec.SelectedIds);
                foreach (var binding in selectionBindings) binding();
                shellView.ResourceSummaryText.text = string.Format(profile.SelectionSummaryFormat,
                    selected.Count, request.MinSelections, request.MaxSelections);
                if (confirmSelection != null)
                    confirmSelection.interactable = selected.Count >= request.MinSelections && selected.Count <= request.MaxSelections;
            };
            if (spec.Cancel != null && request.AllowDecline)
            {
                void Cancel()
                {
                    using var inputRead = registry.BeginInputRead?.Invoke();
                    if (submitted || (!spec.ReadOnly && !CanAct())) return;
                    submitted = true;
                    spec.Cancel();
                }
                if (spec.ReadOnly && spec.CloseOnBackgroundClick)
                    shellView.ConfigureBackgroundDismiss(Cancel);
                else
                {
                    var cancel = CreateButton(panel, "Cancel Selection",
                        string.IsNullOrEmpty(spec.CancelLabel) ? profile.SelectionCancelLabel : spec.CancelLabel, 18, false);
                    cancel.onClick.AddListener(Cancel);
                }
            }
            if (cardMode && !spec.ReadOnly)
            {
                var expansion = registry.GetComponentInParent<GameplayExpansionUi>(true);
                if (expansion != null && expansion.CanPreviewPreparationEnterprises(request))
                {
                    var preview = shellView.AcquirePreparationPreviewButton();
                    YC.PlayerJourney.PlayerAutomationId.Attach(preview.gameObject, "preparation.inspect_enterprises");
                    preview.onClick.AddListener(() => {
                        using var inputRead = registry.BeginInputRead?.Invoke();
                        if (!CanAct()) return;
                        float position = shellView.ScrollPosition;
                        bool CurrentSource() => ReferenceEquals(selectionBinding, currentBinding) && view == shellView &&
                            (spec.IsCurrent == null || spec.IsCurrent());
                        bool noFrame = GameplayHudFrame.Active == null;
                        if (expansion.OpenPreparationEnterprisePreview(request, shellView.transform.parent as RectTransform, CurrentSource, () => {
                            if (!CurrentSource()) { Hide(); return; }
                            if (noFrame) shellView.gameObject.SetActive(true);
                            shellView.RestoreScrollPosition(position);
                        }) && noFrame) shellView.gameObject.SetActive(false);
                    });
                }
            }
        }

        private static void RenderEffectRowDocument(Text label, GameplayTextDocument document,
            Action<Component, GameplayTextDocument, bool> render)
        {
            var host = label == null ? null : label.GetComponent<GameplayTextView>();
            if (host == null || render == null)
                throw new InvalidOperationException("选择执行条目缺少正式玩法文档宿主或渲染入口。");
            host.SetVisibilityBindingGuard(GameplayHudFrame.Active?.CreateEffectPageVisibilityGuard(host.transform));
            render(host, document, false);
        }

        public void AddResourceAllocation(RectTransform panel, ResourceAllocationSpec spec)
        {
            var prompt = spec.ResolvePromptDocument();
            AddHeading(panel, spec.Title, prompt == null ? spec.Description : null);
            var shellView = ResolveView(panel);
            if (prompt != null && !shellView.TryRenderGameplayHeading(prompt, spec.RenderText, out var headingReason))
            {
                Debug.LogWarning("数量正式正文未接入：" + headingReason, shellView);
                AddHeading(panel, spec.Title, spec.Description);
            }
            shellView.ConfigureResourceScroll();
            var count = spec.Labels == null ? 0 : spec.Labels.Count;
            if (spec.VisibleRows != null && spec.VisibleRows.Count != count)
                throw new InvalidOperationException("资源行显示集合与原资源索引不一致。");
            var values = new int[count];
            int Maximum(int index) => Mathf.Max(0, spec.Maximums != null && index < spec.Maximums.Count
                ? spec.Maximums[index] : (spec.ExactTotal >= 0 ? spec.ExactTotal : int.MaxValue));
            for (var i = 0; i < count; i++)
            {
                var initial = spec.InitialValues != null && i < spec.InitialValues.Count
                    ? spec.InitialValues[i] : (spec.ExactTotal >= 0 && i == 0 ? spec.ExactTotal : 0);
                if (spec.VisibleRows != null && !spec.VisibleRows[i] && initial != 0)
                    throw new InvalidOperationException("隐藏资源行不能包含待编辑数量。");
                values[i] = Mathf.Clamp(initial, 0, Maximum(i));
            }
            var valueTexts = new Text[count];
            var rows = new EffectDialogResourceRowView[count];
            var validInputs = new bool[count];
            for (var i = 0; i < count; i++) validInputs[i] = true;
            var decreases = new Button[count];
            var increases = new Button[count];
            var summary = shellView.ResourceSummaryText;
            summary.gameObject.SetActive(!string.IsNullOrEmpty(spec.SummaryName));
            if (summary.gameObject.activeSelf) summary.gameObject.name = spec.SummaryName;
            var submitted = false;
            bool CanAct() => !submitted && shellView != null && shellView.gameObject.activeInHierarchy &&
                !GameplayHudFrame.EffectInputSuspended && (spec.IsCurrent == null || spec.IsCurrent());
            long Total() { long total = 0; foreach (var value in values) total += value; return total; }
            bool Valid() => spec.IsTotalAllowed(Total()) &&
                (spec.IsValidAllocation == null || spec.IsValidAllocation(values)) &&
                (spec.CanConfirm == null || spec.CanConfirm());
            Button confirmButton = null;
            Button cancelButton = null;
            Action refresh = () =>
            {
                var total = Total();
                for (var i = 0; i < count; i++)
                {
                    if (rows[i] == null) continue;
                    values[i] = Mathf.Clamp(values[i], 0, Maximum(i));
                    if (rows[i].ValueInput != null) { if (validInputs[i]) rows[i].ValueInput.SetTextWithoutNotify(values[i].ToString()); }
                    else valueTexts[i].text = values[i].ToString();
                    rows[i].RenderDraft(spec.Labels[i], Maximum(i), values[i],
                        spec.UnitPrices != null && i < spec.UnitPrices.Count ? (int?)spec.UnitPrices[i] : null,
                        spec.ShowInventoryPreview,!spec.HideResourceIdentity);
                    if(spec.CountLimitFormat!=null)rows[i].RenderCountLimit(Maximum(i),spec.CountLimitFormat);
                    var editable = !submitted && (spec.CanEdit == null || spec.CanEdit());
                    if (rows[i].ValueInput != null) rows[i].ValueInput.interactable = editable;
                    decreases[i].interactable = editable && values[i] > 0;
                    increases[i].interactable = editable && values[i] < Maximum(i) &&
                        spec.CanIncreaseTotal(total, values[i]);
                }
                if (cancelButton != null && !string.IsNullOrEmpty(spec.CancelDraftLabel))
                    cancelButton.GetComponentInChildren<Text>().text = total > 0 ? spec.CancelDraftLabel : spec.CancelLabel;
                if(cancelButton!=null)cancelButton.interactable=!submitted && (spec.CanCancel==null || spec.CanCancel());
                var snapshot = new List<int>(values).AsReadOnly();
                if (summary.gameObject.activeSelf && spec.FormatSummary != null)
                    summary.text = spec.FormatSummary(snapshot);
                spec.DraftValidityChanged?.Invoke(Array.TrueForAll(validInputs, valid => valid));
                spec.DraftChanged?.Invoke(snapshot);
                if (confirmButton != null) confirmButton.interactable = !submitted && Valid() && Array.TrueForAll(validInputs, valid => valid);
            };
            for (var i = 0; i < count; i++)
            {
                if (spec.VisibleRows != null && !spec.VisibleRows[i]) continue;
                var index = i;
                var row = shellView.CreateResourceRow();
                rows[i] = row;
                row.gameObject.name = "Resource Allocation Row " + i;
                row.Label.gameObject.name = spec.LabelNamePrefix + i;
                var rowDocument = spec.ResolveRowDocument(i);
                if (rowDocument != null && !row.TryRenderGameplayLabel(rowDocument, spec.RenderText, out var rowReason))
                {
                    Debug.LogWarning("数量正式行文案未接入：" + spec.RowIds[i] + " / " + rowReason, row);
                    rowDocument = null;
                }
                if (rowDocument == null)
                    row.Label.text = spec.FormatRowLabel == null ? spec.Labels[i] : spec.FormatRowLabel(i,
                        spec.Labels[i], spec.UnitPrices != null && i < spec.UnitPrices.Count ? spec.UnitPrices[i] : 0);
                valueTexts[i] = row.ValueText;
                valueTexts[i].gameObject.name = spec.ValueNamePrefix + i;
                if (row.ValueInput != null)
                {
                    row.ValueInput.onValueChanged.RemoveAllListeners();
                    row.ValueInput.onEndEdit.RemoveAllListeners();
                    row.ValueInput.onValueChanged.AddListener(value =>
                    {
                        if (!CanAct() || (spec.CanEdit != null && !spec.CanEdit())) return;
                        validInputs[index] = int.TryParse(value, out var amount) && amount >= 0 && amount <= Maximum(index) &&
                            (spec.TrySetAmount == null || spec.TrySetAmount(index,amount));
                        if (validInputs[index])
                        {
                            if (spec.ExclusiveChoice && amount > 0) Array.Clear(values, 0, values.Length);
                            values[index] = amount; refresh();
                        }
                        else spec.DraftValidityChanged?.Invoke(false);
                        if (confirmButton != null) confirmButton.interactable = Valid() && Array.TrueForAll(validInputs, valid => valid);
                    });
                    row.ValueInput.onEndEdit.AddListener(_ =>
                    {
                        if (!CanAct() || (spec.CanEdit != null && !spec.CanEdit())) return;
                        validInputs[index] = true;
                        refresh();
                    });
                }
                decreases[i] = row.DecreaseButton;
                decreases[i].gameObject.name = spec.DecreaseNamePrefix + i;
                decreases[i].onClick.RemoveAllListeners();
                decreases[i].onClick.AddListener(() =>
                {
                    if (!CanAct() || (spec.CanEdit != null && !spec.CanEdit()) || values[index] <= 0) return;
                    if(spec.TrySetAmount!=null && !spec.TrySetAmount(index,values[index]-1))return;
                    values[index]--; validInputs[index] = true; refresh();
                });
                increases[i] = row.IncreaseButton;
                increases[i].gameObject.name = spec.IncreaseNamePrefix + i;
                increases[i].onClick.RemoveAllListeners();
                increases[i].onClick.AddListener(() =>
                {
                    if (!CanAct() || (spec.CanEdit != null && !spec.CanEdit()) || values[index] >= Maximum(index) || !spec.CanIncreaseTotal(Total(), values[index])) return;
                    if(spec.TrySetAmount!=null && !spec.TrySetAmount(index,values[index]+1))return;
                    if (spec.ExclusiveChoice) Array.Clear(values, 0, values.Length);
                    values[index]++; validInputs[index] = true; refresh();
                });
            }
            confirmButton = CreateButton(panel, spec.ConfirmName, spec.ConfirmLabel, 18);
            confirmButton.onClick.AddListener(() =>
            {
                if (!CanAct() || !Valid() || !Array.TrueForAll(validInputs, valid => valid)) return;
                submitted = true;
                if(spec.TrySetAmount!=null)refresh();
                var result = new List<int>(values).AsReadOnly();
                if (spec.CloseBeforeConfirm) Hide();
                spec.Confirm?.Invoke(result);
            });
            if (spec.Cancel != null)
            {
                var cancel = CreateButton(panel, spec.CancelName, spec.CancelLabel, 18, false);
                cancelButton = cancel;
                cancel.onClick.AddListener(() =>
                {
                    if (!CanAct() || spec.CanCancel!=null && !spec.CanCancel()) return;
                    submitted = true;
                    if(spec.TrySetAmount!=null)refresh();
                    if (spec.CloseBeforeCancel) Hide();
                    spec.Cancel();
                });
            }
            shellView.BindResourceAllocation(spec.Request?.InteractionId ?? spec.InteractionId,
                confirmButton, Array.AsReadOnly(rows.Where(row => row != null).ToArray()), spec.IsCurrent);
            refresh();
        }

        public static void AddHeading(
            RectTransform panel,
            string title,
            string description,
            float descriptionHeight = 70f,
            string titleName = "Title",
            string descriptionName = "Description",
            int titleSize = 27)
        {
            if (panel == null)
            {
                return;
            }

            ResolveView(panel).ConfigureHeading(
                title,
                description,
                descriptionHeight,
                titleName,
                descriptionName,
                titleSize);
        }

        public static void AddCountedHeading(RectTransform panel, string format, int count, string description)
        {
            if (panel != null) ResolveView(panel).ConfigureCountedHeading(format, count, description);
        }

        public static Text CreateText(Transform parent, string name, string value, int fontSize, TextAnchor alignment)
        {
            var shellView = ResolveView(parent);
            var text = shellView.CreateDynamicText(parent);
            text.gameObject.name = name ?? string.Empty;
            text.gameObject.SetActive(true);
            text.text = value ?? string.Empty;
            text.fontSize = fontSize;
            text.color = UiTheme.ValueText;
            text.alignment = alignment;
            text.horizontalOverflow = HorizontalWrapMode.Wrap;
            text.verticalOverflow = VerticalWrapMode.Overflow;
            return text;
        }

        public static Button CreateButton(Transform parent, string name, string label, int fontSize, bool primary = true)
        {
            var shellView = ResolveView(parent);
            var action = shellView.AcquireActionButton(parent as RectTransform, primary);
            action.gameObject.name = name ?? string.Empty;
            action.Label.text = label ?? string.Empty;
            action.Label.raycastTarget = false;
            action.Button.onClick.RemoveAllListeners();
            return action.Button;
        }

        internal static FacilityEffectCardView CreateFacilityCard(RectTransform parent)
        {
            var shellView = ResolveView(parent);
            var card = shellView.CreateFacilityCard();
            return card;
        }

        internal static RectTransform ConfigureCardScroll(RectTransform parent, Vector2 cardSize)
        {
            return ResolveView(parent).ConfigureCardScroll(cardSize);
        }

        private static EffectDialogShellView ResolveView(Transform source)
        {
            if (source == null)
            {
                throw new ArgumentNullException(nameof(source));
            }

            // 挂起中的页面仍归属于原实例；查找归属不以当前显示状态为条件。
            var shellView = source.GetComponentInParent<EffectDialogShellView>(true);
            if (shellView == null)
            {
                throw new InvalidOperationException("Effect dialog content must belong to an EffectDialogShellView prefab instance.");
            }

            return shellView;
        }

        public static void Stretch(RectTransform rect, float inset)
        {
            rect.anchorMin = Vector2.zero;
            rect.anchorMax = Vector2.one;
            rect.offsetMin = new Vector2(inset, inset);
            rect.offsetMax = new Vector2(-inset, -inset);
        }

        public static void SetRect(
            RectTransform rect,
            Vector2 anchorMin,
            Vector2 anchorMax,
            Vector2 size,
            Vector2 position)
        {
            var parentLayout = rect.parent == null ? null : rect.parent.GetComponent<LayoutGroup>();
            if (parentLayout != null && parentLayout.enabled)
            {
                var element = rect.GetComponent<LayoutElement>();
                if (element != null) { element.preferredWidth = size.x; element.preferredHeight = size.y; }
                return;
            }
            rect.anchorMin = anchorMin;
            rect.anchorMax = anchorMax;
            rect.pivot = new Vector2(0.5f, 0.5f);
            rect.sizeDelta = size;
            rect.anchoredPosition = position;
        }
    }
}
