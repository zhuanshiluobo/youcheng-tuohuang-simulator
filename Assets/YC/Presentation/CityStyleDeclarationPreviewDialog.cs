using System;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.UI;
using YC.Domain.CityStyles;
using YC.Domain.SpecialActions;
using YC.Presentation.Workflows;

namespace YC.Presentation
{
    internal sealed class CityStyleDeclarationPreviewDialog : IDisposable
    {
        private static readonly Color SelectableSlotBackground = new Color(0.9f, 0.68f, 0.16f, 0.18f);
        private static readonly Color SelectedSlotBackground = new Color(0.18f, 0.78f, 0.28f, 0.42f);
        private static readonly Color SelectedSlotOutline = new Color(0.48f, 1f, 0.42f, 1f);
        private static readonly Color EmptySlotColor = new Color(1f, 1f, 1f, 0f);
        private static readonly Color ConfirmEnabledColor = new Color(0.2f, 0.62f, 0.18f, 0.98f);
        private readonly GameplayDialogRegistry dialogRegistry;
        private readonly Func<RectTransform> getCanvas;
        private readonly List<CityBoardSlotBinding> slotBindings = new List<CityBoardSlotBinding>();
        private readonly List<int> selectedSlotIndexes = new List<int>();
        private readonly List<Image> cityStyleInfluenceMarkers = new List<Image>();
        private readonly List<SpecialActionDropTargetBinding> specialActionDropTargets =
            new List<SpecialActionDropTargetBinding>();
        private readonly SpecialActionChoiceDialog specialActionPaymentDialog;

        private readonly Dictionary<Image, CityStyleMarkerViewModel> markerModels =
            new Dictionary<Image, CityStyleMarkerViewModel>();
        private readonly List<Image> draggedMarkerImages = new List<Image>();

        private CityStyleOptionsViewModel model;
        private CityStyleDeclarationPreviewView view;
        private CityStyleDeclarationPreviewView reusableView, reusablePrefab;
        private object pageBinding;
        private bool CurrentPage(object binding) => ReferenceEquals(pageBinding, binding) && IsShowing;
        private GameObject previewCanvasObject;
        private GameObject overlayObject;
        private RawImage cityStyleCardImage;
        private RectTransform cityStyleInfluenceMarkerRoot;
        private Text cityStyleCardPlaceholder;
        private Text cityStyleTitleText;
        private Text matchStatusText;
        private Text specialActionHintText;
        private Text boardTitleText;
        private RectTransform cityBoardRect;
        private Button confirmDeclarationButton;
        private Outline boardOutline;
        private int currentCityStyleIndex;
        private bool selectingFacilities;
        private bool submitting;
        private float nextRefresh;
        private string projectionSignature;
        private bool lastVisible;
        private int selectionRotation;
        private bool leftPointerHeld;
        private bool hasLastPointerPosition;
        private Vector2 lastPointerPosition;
        private Vector2Int boardGestureScreenSize;
        private readonly Vector3[] boardGestureCorners = new Vector3[4];
        private bool selectionCanConfirm;
        private string selectionReason = string.Empty;
        private int selectionRequiredFacilityCount;
        private int selectionSelectedFacilityCount;
        private RectTransform specialActionDragGhost;
        private CityStyleMarkerViewModel draggedSpecialActionMarker;
        private GameObject specialActionConfirmationObject;
        private CityStyleMarkerViewModel pendingSpecialActionConfirmation;

        internal CityStyleDeclarationPreviewDialog(
            GameplayDialogRegistry dialogRegistry,
            Func<RectTransform> canvasProvider)
        {
            this.dialogRegistry = dialogRegistry ?? throw new ArgumentNullException(nameof(dialogRegistry));
            getCanvas = canvasProvider ?? throw new ArgumentNullException(nameof(canvasProvider));
            specialActionPaymentDialog = new SpecialActionChoiceDialog(
                this.dialogRegistry,
                () => view == null ? null : view.RootRect);
        }

        public bool IsShowing
        {
            get
            {
                return view != null && view.gameObject.activeInHierarchy &&
                       overlayObject != null && overlayObject.activeInHierarchy && view.Panel.gameObject.activeInHierarchy;
            }
        }

        public bool IsSelecting
        {
            get { return selectingFacilities; }
        }

        internal bool OwnsPage(GameObject page) => page != null && view != null && view.gameObject == page &&
            model != null && pageBinding != null;

        public string CurrentCityStyleId
        {
            get
            {
                var option = GetCurrentOption();
                return option == null ? string.Empty : option.CityStyleId;
            }
        }

        public IReadOnlyList<int> SelectedSlotIndexes
        {
            get { return selectedSlotIndexes.AsReadOnly(); }
        }

        public bool CanConfirm
        {
            get { return selectionCanConfirm; }
        }

        public string MatchStatus
        {
            get { return matchStatusText == null ? string.Empty : matchStatusText.text; }
        }

        public void Show(CityStyleOptionsViewModel viewModel)
        {
            using var measurement = UiRegressionMetrics.Measure("declare.show");
            HideInternal(false, model != null && viewModel != null && model.ContextKey == viewModel.ContextKey);
            var canvasTransform = getCanvas();
            if (canvasTransform == null || viewModel == null)
            {
                return;
            }

            model = viewModel;
            pageBinding = new object();
            currentCityStyleIndex = ResolveInitialCityStyleIndex(viewModel);
            var initialOption = GetCurrentOption();
            selectingFacilities = model.DeclareMode && initialOption != null && initialOption.CanDeclare;
            BuildUi();
            if (view == null)
            {
                model = null;
                selectingFacilities = false;
                return;
            }

            view.RenderOptions(model, dialogRegistry.CardVisualCatalog, SelectCityStyle);
            projectionSignature = Signature(model);
            BuildCityBoard();
            RenderCurrentCityStyle();
            if (initialOption != null)
            {
                ValidateCurrentSelection();
            }
            lastVisible = IsShowing;
            nextRefresh = Time.unscaledTime + .25f;
        }

        public void RefreshProjection(bool force = false)
        {
            using var measurement = UiRegressionMetrics.Measure("declare.refresh");
            if (model == null || view == null) return;
            if (submitting)
            {
                var status = model.SubmissionStatus?.Invoke() ?? CityStyleSubmissionStatus.Applied;
                if (status == CityStyleSubmissionStatus.Pending) return;
                if (status == CityStyleSubmissionStatus.Applied) { HideInternal(false); return; }
                submitting = false;
                force = true;
            }
            if (model.Refresh == null) return;
            if (!force && Time.unscaledTime < nextRefresh) return;
            nextRefresh = Time.unscaledTime + .25f;
            var next = model.Refresh();
            if (next == null || next.ContextKey != model.ContextKey) { HideInternal(false); return; }
            if (!IsShowing) { EndLeftPointerGesture(); CancelSpecialActionDrag(); }
            var visibilityChanged = lastVisible != IsShowing;
            lastVisible = IsShowing;
            if (!force && !visibilityChanged && ReferenceEquals(next, model)) return;
            var signature = Signature(next);
            // 生产模型只在正式上下文改变时换对象；同签名也须接纳恢复/内容/配置的新身份。
            var id = CurrentCityStyleId;
            model = next;
            projectionSignature = signature;
            var index = model.Options.ToList().FindIndex(o => o.CityStyleId == id);
            if (index < 0) { index = 0; selectedSlotIndexes.Clear(); }
            currentCityStyleIndex = index;
            selectedSlotIndexes.RemoveAll(slot => !model.CityBoardSlots.Any(s => s.SlotIndex == slot && !s.Used && !string.IsNullOrEmpty(s.FacilityId)));
            selectingFacilities = model.DeclareMode && GetCurrentOption() != null && GetCurrentOption().CanDeclare;
            EndLeftPointerGesture();
            BuildCityBoard();
            view.RenderOptions(model, dialogRegistry.CardVisualCatalog, SelectCityStyle);
            RenderCurrentCityStyle();
            ValidateCurrentSelection();
        }

        private static string Signature(CityStyleOptionsViewModel p) => p.Revision + "|" +
            string.Join(";", p.Options.Select(o => o.CityStyleId + ":" + o.CanDeclare + ":" + o.Reason)) + "|" +
            string.Join(";", p.CityBoardSlots.Select(s => s.SlotIndex + ":" + s.FacilityId + ":" + s.Used)) + "|" +
            string.Join(";", p.CityStyleMarkers.Select(m => m.PlayerId + ":" + m.CityStyleId + ":" + m.MarkerArea + ":" + m.CanDragForSpecialAction));

        public void Hide()
        {
            HideInternal(true);
        }

        private void BuildUi()
        {
            var canvas = getCanvas();
            var frame = GameplayHudFrame.Active;
            var parent = frame == null || frame.ContentRect == null ? canvas : frame.ContentRect;
            if (reusableView != null && (reusableView.transform.parent != parent ||
                reusablePrefab != dialogRegistry.CityStyleDeclarationPreviewPrefab)) ReleaseReusableView();
            view = dialogRegistry.InstantiateCityStyleDeclarationPreview(canvas, reusableView, () => HideInternal(false));
            if (view == null)
            {
                return;
            }
            reusableView = view;
            reusablePrefab = dialogRegistry.CityStyleDeclarationPreviewPrefab;

            view.PrepareForUse();
            previewCanvasObject = view.gameObject;
            overlayObject = view.OverlayObject;
            cityStyleCardImage = view.CityStyleCardImage;
            cityStyleInfluenceMarkerRoot = view.CityStyleInfluenceMarkerRoot;
            cityStyleCardPlaceholder = view.CityStyleCardPlaceholder;
            cityStyleTitleText = view.CityStyleTitleText;
            matchStatusText = view.MatchStatusText;
            specialActionHintText = view.SpecialActionHintText;
            boardTitleText = view.BoardTitleText;
            cityBoardRect = view.CityBoardRect;
            confirmDeclarationButton = view.ConfirmDeclarationButton;
            boardOutline = view.BoardOutline;

            var page = pageBinding;
            view.CloseButton.onClick.AddListener(() => { if (CurrentPage(page)) Hide(); });
            view.ViewFacilitySupply.onClick.AddListener(() => {
                if (CurrentPage(page) && !GameplayHudFrame.InformationInputBlockedThisFrame)
                    GameplayHudFrame.Active?.InspectFacilitySupplyRequested?.Invoke(view.gameObject);
            });
            view.RenderMode(model);
            confirmDeclarationButton.onClick.AddListener(() => {
                if (!CurrentPage(page)) return;
                if (model.DeclareMode) ConfirmDeclaration(); else Hide();
            });
            view.InputHandler.Configure(() => { if (CurrentPage(page)) ClearCurrentSelection(); },
                () => { if (CurrentPage(page)) HandleBackNavigation(); });
            view.BoardPointerHandler.Configure(
                point => { if (CurrentPage(page)) OnBoardLeftPointerDown(point); },
                point => { if (CurrentPage(page)) OnLeftPointerDrag(point); },
                () => { if (CurrentPage(page)) EndLeftPointerGesture(); });

            var boardTexture = dialogRegistry.CardVisualCatalog.GetCityBoard();
            view.CityBoardImage.texture = boardTexture;
            view.CityBoardImage.color = boardTexture == null ? UiTheme.ScrollBackground : Color.white;
        }

        private void BuildCityBoard()
        {
            using var measurement = UiRegressionMetrics.Measure("declare.board_bind");
            slotBindings.Clear();
            if (cityBoardRect == null || view == null)
            {
                return;
            }

            for (var slotIndex = 0; slotIndex < CityBoardSlotLayout.SlotCount; slotIndex++)
            {
                var slotModel = FindCityBoardSlot(slotIndex);
                var facilityId = slotModel == null ? string.Empty : slotModel.FacilityId;
                var occupied = !string.IsNullOrEmpty(facilityId);
                var used = occupied && slotModel.Used;
                var slot = view.GetCityBoardSlot(slotIndex);
                var slotRect = slot.Root;
                slotRect.gameObject.name = "宣告槽位 " + (slotIndex + 1);
                SetCityBoardSlotRect(slotRect, slotIndex);
                slotRect.localEulerAngles = used ? new Vector3(0f, 0f, 180f) : Vector3.zero;

                var slotImage = slot.Image;
                slotImage.color = occupied ? SelectableSlotBackground : EmptySlotColor;
                slotImage.raycastTarget = true;
                var slotOutline = slot.Outline;
                slotOutline.effectColor = occupied ? UiTheme.GoldOutlineThin : EmptySlotColor;
                slotOutline.effectDistance = view.CardInteractionLayoutProfile.NormalOutlineDistance;
                var slotButton = slot.Button;
                slotButton.transition = Selectable.Transition.None;
                slotButton.interactable = false;
                var facilitySprite = occupied
                    ? dialogRegistry.CardVisualCatalog.GetFacility(facilityId)
                    : null;
                CardArtworkView.Set(slot.FacilityImage, facilitySprite);
                slot.FacilityImage.color = Color.white;
                slot.FacilityImage.raycastTarget = false;
                slot.FacilityImage.gameObject.SetActive(facilitySprite != null);
                slot.UsedBadge.SetActive(used);

                var binding = new CityBoardSlotBinding
                {
                    SlotIndex = slotIndex,
                    Rect = slotRect,
                    Image = slotImage,
                    Outline = slotOutline,
                    Button = slotButton,
                    Occupied = occupied,
                    Used = used
                };
                slotBindings.Add(binding);
                var page = pageBinding;
                slot.PointerHandler.Configure(
                    slotIndex,
                    () => CurrentPage(page) && leftPointerHeld,
                    (index, point) => { if (CurrentPage(page)) OnSlotLeftPointerDown(index, point); },
                    (index, point) => { if (CurrentPage(page)) OnSlotLeftPointerEnter(index, point); },
                    point => { if (CurrentPage(page)) OnLeftPointerDrag(point); },
                    () => { if (CurrentPage(page)) EndLeftPointerGesture(); },
                    index => { if (CurrentPage(page)) OnSlotLeftClick(index); });
            }
        }

        private void RenderCurrentCityStyle()
        {
            using var measurement = UiRegressionMetrics.Measure("declare.current_bind");
            var option = GetCurrentOption();
            if (option == null)
            {
                cityStyleTitleText.text = view.EmptyStatus;
                CardArtworkView.Set(cityStyleCardImage, null);
                cityStyleCardImage.gameObject.SetActive(false);
                cityStyleCardPlaceholder.gameObject.SetActive(true);
            }
            else
            {
                cityStyleTitleText.text = option.Name;
                var sprite = dialogRegistry.CardVisualCatalog.GetCityStyle(option.CityStyleId);
                CardArtworkView.Set(cityStyleCardImage, sprite);
                cityStyleCardImage.gameObject.SetActive(sprite != null);
                cityStyleCardPlaceholder.gameObject.SetActive(sprite == null);
            }

            view.SelectOption(option == null ? string.Empty : option.CityStyleId);
            cityStyleCardImage.GetComponentInChildren<CityStyleTrackOverlay>(true).Render(option?.CityStyleId, view.CardBoardVisualLayout.CityStyleVisuals, model.CityStyleMarkers);
            RenderCityStyleInfluenceMarkers(option == null ? string.Empty : option.CityStyleId);
            RenderSpecialActionDropTargets(option == null ? string.Empty : option.CityStyleId);
            RenderSpecialActionHint(option == null ? string.Empty : option.CityStyleId);

            RenderSelectionState();
        }

        private void RenderCityStyleInfluenceMarkers(string cityStyleId)
        {
            CancelSpecialActionDrag();
            markerModels.Clear();
            var displayIndex = 0;
            var markerLayout = new CityStyleMarkerLayoutTracker(view.CardBoardVisualLayout);
            var markers = model == null ? null : model.CityStyleMarkers;
            if (!string.IsNullOrEmpty(cityStyleId) && markers != null)
            {
                foreach (var marker in markers)
                    if (marker != null && marker.CityStyleId == cityStyleId)
                        markerLayout.Register(marker.CityStyleId, marker.MarkerArea, marker.PlayerId);
                for (var markerIndex = 0; markerIndex < markers.Count; markerIndex++)
                {
                    var marker = markers[markerIndex];
                    if (marker == null || marker.CityStyleId != cityStyleId)
                    {
                        continue;
                    }

                    AddCityStyleInfluenceMarker(marker, markerLayout, displayIndex++);
                }
            }

            for (var markerIndex = displayIndex;
                 markerIndex < cityStyleInfluenceMarkers.Count;
                 markerIndex++)
            {
                cityStyleInfluenceMarkers[markerIndex].gameObject.SetActive(false);
            }
        }

        private void AddCityStyleInfluenceMarker(
            CityStyleMarkerViewModel markerModel,
            CityStyleMarkerLayoutTracker markerLayout,
            int displayIndex)
        {
            var placement = markerLayout.Next(
                markerModel.CityStyleId,
                markerModel.MarkerArea,
                markerModel.PlayerId);
            var marker = EnsureCityStyleInfluenceMarker(displayIndex);
            if (marker == null)
            {
                return;
            }

            CityStyleMarkerRenderer.Configure(
                view.CardBoardVisualLayout,
                marker,
                "样式预览影响力 玩家" + markerModel.PlayerId + " 标记" + (displayIndex + 1),
                view.CardBoardVisualLayout.CityStyleVisuals.PlayerColor((int)markerModel.PlayerColor, Color.white),
                marker.sprite,
                view.CardBoardVisualLayout.DeclarationPreviewMarkerSize,
                markerModel.CityStyleId,
                placement);
            markerModels[marker] = markerModel;
            marker.raycastTarget = markerModel.CanDragForSpecialAction;
            var markerButton = marker.GetComponent<Button>();
            markerButton.transition = Selectable.Transition.None;
            markerButton.interactable = markerModel.CanDragForSpecialAction;
            var page = pageBinding;
            marker.GetComponent<CardPointerInteraction>().ConfigureDrag(
                () => CurrentPage(page) && markerModel.CanDragForSpecialAction &&
                      model != null &&
                      model.TryUseSpecialAction != null &&
                      !IsSpecialActionModalOpen(),
                eventData => { if (CurrentPage(page)) BeginSpecialActionDrag(markerModel, marker, eventData); },
                eventData => { if (CurrentPage(page)) FacilityCardDragUtility.MoveDragGhost(specialActionDragGhost, eventData); },
                eventData => { if (CurrentPage(page)) EndSpecialActionDrag(markerModel, eventData); },
                () => { if (CurrentPage(page)) CancelSpecialActionDrag(); });
        }

        private Image EnsureCityStyleInfluenceMarker(int markerIndex)
        {
            if (cityStyleInfluenceMarkerRoot == null || view == null)
            {
                return null;
            }

            while (cityStyleInfluenceMarkers.Count <= markerIndex)
            {
                var image = view.CreateInfluenceMarker();
                if (image == null)
                {
                    return null;
                }

                cityStyleInfluenceMarkers.Add(image);
            }

            return cityStyleInfluenceMarkers[markerIndex];
        }

        private void RenderSpecialActionDropTargets(string cityStyleId)
        {
            var requiredAreas = new List<string>();
            var markers = model == null ? null : model.CityStyleMarkers;
            if (!string.IsNullOrEmpty(cityStyleId) && markers != null)
            {
                for (var i = 0; i < markers.Count; i++)
                {
                    var marker = markers[i];
                    if (marker != null &&
                        marker.CityStyleId == cityStyleId &&
                        marker.CanDragForSpecialAction &&
                        !string.IsNullOrEmpty(marker.LegalDropArea) &&
                        !requiredAreas.Contains(marker.LegalDropArea))
                    {
                        requiredAreas.Add(marker.LegalDropArea);
                    }
                }
            }

            for (var i = 0; i < requiredAreas.Count; i++)
            {
                var binding = EnsureSpecialActionDropTarget(i);
                if (binding == null)
                {
                    continue;
                }

                var area = requiredAreas[i];
                binding.MarkerArea = area;
                binding.Target.Configure(area);
                var bounds = CityStyleMarkerRenderer.ResolveSpecialActionAreaBounds(
                    view.CardBoardVisualLayout,
                    cityStyleId,
                    area);
                binding.Rect.anchorMin = new Vector2(bounds.xMin, bounds.yMin);
                binding.Rect.anchorMax = new Vector2(bounds.xMax, bounds.yMax);
                binding.Rect.pivot = view.CardInteractionLayoutProfile.DragGhostLayout.RootLayout.Pivot;
                var offset = cityStyleCardImage.GetComponentInChildren<CityStyleTrackOverlay>(true)
                    .TrackOffset(cityStyleId, area, view.CardBoardVisualLayout.CityStyleVisuals);
                binding.Rect.offsetMin = offset;
                binding.Rect.offsetMax = offset;
                binding.Rect.gameObject.name = "特殊行动合法落区 " + area;
                binding.Rect.gameObject.SetActive(false);
            }

            for (var i = requiredAreas.Count; i < specialActionDropTargets.Count; i++)
            {
                specialActionDropTargets[i].Rect.gameObject.SetActive(false);
            }
        }

        private SpecialActionDropTargetBinding EnsureSpecialActionDropTarget(int index)
        {
            while (specialActionDropTargets.Count <= index)
            {
                var target = view == null ? null : view.CreateSpecialActionDropTarget();
                if (target == null)
                {
                    return null;
                }

                var targetObject = target.gameObject;
                var image = targetObject.GetComponent<Image>();
                var outline = targetObject.GetComponent<Outline>();
                specialActionDropTargets.Add(new SpecialActionDropTargetBinding
                {
                    Rect = targetObject.GetComponent<RectTransform>(),
                    Image = image,
                    Outline = outline,
                    Target = target
                });
            }

            return specialActionDropTargets[index];
        }

        private void RenderSpecialActionHint(string cityStyleId)
        {
            if (specialActionHintText == null)
            {
                return;
            }

            specialActionHintText.text = string.Empty;
            var markers = model == null ? null : model.CityStyleMarkers;
            if (markers == null)
            {
                return;
            }

            for (var i = 0; i < markers.Count; i++)
            {
                var marker = markers[i];
                if (marker == null || marker.CityStyleId != cityStyleId ||
                    string.IsNullOrEmpty(marker.SpecialActionId))
                {
                    continue;
                }

                if (marker.CanDragForSpecialAction)
                {
                    specialActionHintText.text = view.SpecialActionReady;
                    specialActionHintText.color = new Color(0.48f, 1f, 0.42f, 1f);
                    return;
                }

                if (!string.IsNullOrEmpty(marker.SpecialActionDisabledReason))
                {
                    specialActionHintText.text = string.Format(view.SpecialUnavailableFormat, marker.SpecialActionDisabledReason);
                    specialActionHintText.color = new Color(1f, 0.68f, 0.28f, 1f);
                    return;
                }
            }
        }

        private void BeginSpecialActionDrag(
            CityStyleMarkerViewModel markerModel,
            Image markerImage,
            PointerEventData eventData)
        {
            if (!IsShowing || submitting || IsSpecialActionModalOpen())
            {
                return;
            }

            CancelSpecialActionDrag();
            if (markerModel == null || markerImage == null ||
                !markerModel.CanDragForSpecialAction ||
                string.IsNullOrEmpty(markerModel.LegalDropArea))
            {
                return;
            }

            draggedSpecialActionMarker = markerModel;
            var canvasRect = previewCanvasObject == null
                ? null
                : previewCanvasObject.GetComponent<RectTransform>();
            specialActionDragGhost = FacilityCardDragUtility.CreateDragGhost(
                canvasRect,
                markerImage.rectTransform,
                null,
                string.Empty,
                null,
                view.CardInteractionLayoutProfile.DragGhostLayout);
            if (specialActionDragGhost != null)
            {
                specialActionDragGhost.gameObject.name = "特殊行动影响力拖动虚影";
                specialActionDragGhost.GetComponent<RawImage>().enabled = false;
                foreach (var pair in markerModels)
                {
                    var candidate = pair.Value;
                    var sameGroup = candidate == markerModel ||
                        (markerModel.SpecialActionId == SpecialActionDatabase.MilitaryIndustrialArea &&
                         candidate.SpecialActionId == markerModel.SpecialActionId &&
                         candidate.CityStyleId == markerModel.CityStyleId &&
                         candidate.PlayerId == markerModel.PlayerId &&
                         candidate.CanDragForSpecialAction);
                    if (!sameGroup || !pair.Key.gameObject.activeInHierarchy) continue;
                    var source = pair.Key;
                    var image = FacilityCardDragUtility.CreateDragMemberImage(specialActionDragGhost);
                    image.gameObject.name = "影响力拖动组成员";
                    image.rectTransform.sizeDelta = source.rectTransform.rect.size;
                    image.rectTransform.anchoredPosition =
                        canvasRect.InverseTransformPoint(source.transform.position) -
                        canvasRect.InverseTransformPoint(markerImage.transform.position);
                    image.sprite = source.sprite;
                    image.color = source.color;
                    image.preserveAspect = true;
                    image.raycastTarget = false;
                    var countLabel = source.GetComponentInChildren<Text>(true);
                    if (countLabel != null)
                        UnityEngine.Object.Instantiate(countLabel, image.transform, false).raycastTarget = false;

                    source.enabled = false;
                    if (countLabel != null) countLabel.enabled = false;
                    draggedMarkerImages.Add(source);
                }

                FacilityCardDragUtility.MoveDragGhost(specialActionDragGhost, eventData);
            }

            SetSpecialActionDropTargetsVisible(markerModel.LegalDropArea, true);
            if (specialActionHintText != null)
            {
                specialActionHintText.text = view.SpecialActionDrop;
                specialActionHintText.color = new Color(0.48f, 1f, 0.42f, 1f);
            }
        }

        private void EndSpecialActionDrag(
            CityStyleMarkerViewModel markerModel,
            PointerEventData eventData)
        {
            var dropArea = ResolveSpecialActionDropArea(eventData);
            var legal = markerModel != null &&
                        markerModel == draggedSpecialActionMarker &&
                        !string.IsNullOrEmpty(markerModel.LegalDropArea) &&
                        markerModel.LegalDropArea == dropArea;
            CancelSpecialActionDrag();

            if (!legal)
            {
                if (specialActionHintText != null)
                {
                    specialActionHintText.text = view.SpecialActionCancelled;
                    specialActionHintText.color = new Color(1f, 0.48f, 0.32f, 1f);
                }

                return;
            }

            if (!string.IsNullOrEmpty(markerModel.SpecialActionWarning))
            {
                ShowSpecialActionWarningConfirmation(markerModel);
                return;
            }

            ContinueSpecialActionFromMarker(markerModel);
        }

        private void ShowSpecialActionWarningConfirmation(CityStyleMarkerViewModel markerModel)
        {
            HideSpecialActionWarningConfirmation();
            if (markerModel == null || overlayObject == null || view == null)
            {
                return;
            }

            pendingSpecialActionConfirmation = markerModel;
            specialActionConfirmationObject = view.SpecialActionWarningObject;
            view.SpecialActionWarningMessage.text =
                markerModel.SpecialActionWarning + view.WarningSuffix;
            view.CancelSpecialActionWarningButton.onClick.RemoveAllListeners();
            view.ConfirmSpecialActionWarningButton.onClick.RemoveAllListeners();
            view.CancelSpecialActionWarningButton.onClick.AddListener(HideSpecialActionWarningConfirmation);
            view.ConfirmSpecialActionWarningButton.onClick.AddListener(ConfirmPendingSpecialAction);
            view.Panel.gameObject.SetActive(false);
            specialActionConfirmationObject.SetActive(true);
            specialActionConfirmationObject.transform.SetAsLastSibling();
        }

        private void ConfirmPendingSpecialAction()
        {
            var marker = pendingSpecialActionConfirmation;
            HideSpecialActionWarningConfirmation();
            if (marker != null)
            {
                ContinueSpecialActionFromMarker(marker);
            }
        }

        private void ContinueSpecialActionFromMarker(CityStyleMarkerViewModel markerModel)
        {
            if (markerModel == null)
            {
                return;
            }

            // 支付选择属于主链中 Condition 的左 Effect，由权威交互请求唤起原支付弹窗。
            int amount = markerModel.SpecialActionId == SpecialActionDatabase.CompositePowerSystem ? -1 : 0;
            TrySubmitSpecialActionFromMarker(markerModel, amount, amount);
        }

        private void CancelCompositePowerPayment(CityStyleMarkerViewModel markerModel)
        {
            specialActionPaymentDialog.Hide();
            RenderSpecialActionHint(markerModel == null ? CurrentCityStyleId : markerModel.CityStyleId);
            if (specialActionHintText != null)
            {
                specialActionHintText.text = view.SpecialActionCancelled;
                specialActionHintText.color = new Color(1f, 0.68f, 0.28f, 1f);
            }
        }

        private void TrySubmitSpecialActionFromMarker(
            CityStyleMarkerViewModel markerModel,
            int originiumAmount,
            int ironAmount)
        {
            if (!IsShowing || submitting) return;
            RefreshProjection(true);
            var activeModel = model;
            var attemptedView = view;
            if (activeModel == null || activeModel.TryUseSpecialAction == null || markerModel == null ||
                !activeModel.CityStyleMarkers.Any(m => m.MarkerId == markerModel.MarkerId &&
                    m.SpecialActionId == markerModel.SpecialActionId && m.CanDragForSpecialAction))
            {
                return;
            }

            CancelSpecialActionDrag();
            if (attemptedView != null)
            {
                attemptedView.gameObject.SetActive(false);
            }

            submitting = true;
            var succeeded = activeModel.TryUseSpecialAction(
                markerModel.SpecialActionId,
                markerModel.MarkerId,
                originiumAmount,
                ironAmount);
            if (succeeded)
            {
                if (activeModel.SubmissionStatus?.Invoke() == CityStyleSubmissionStatus.Pending)
                {
                    if (ReferenceEquals(view, attemptedView)) attemptedView.gameObject.SetActive(true);
                    return;
                }
                if (ReferenceEquals(view, attemptedView))
                {
                    HideInternal(false);
                }

                return;
            }

            if (ReferenceEquals(view, attemptedView) && attemptedView != null)
            {
                submitting = false;
                attemptedView.gameObject.SetActive(true);
                RenderSpecialActionHint(markerModel.CityStyleId);
            }
        }

        private void HideSpecialActionWarningConfirmation()
        {
            pendingSpecialActionConfirmation = null;
            if (specialActionConfirmationObject == null)
            {
                return;
            }

            if (view != null)
            {
                view.CancelSpecialActionWarningButton.onClick.RemoveAllListeners();
                view.ConfirmSpecialActionWarningButton.onClick.RemoveAllListeners();
            }

            specialActionConfirmationObject.SetActive(false);
            if (view != null) view.Panel.gameObject.SetActive(true);
            specialActionConfirmationObject = null;
        }

        private string ResolveSpecialActionDropArea(PointerEventData eventData)
        {
            var hit = eventData == null ? null : eventData.pointerCurrentRaycast.gameObject;
            var current = hit == null ? null : hit.transform;
            while (current != null)
            {
                var target = current.GetComponent<CityStyleSpecialActionDropTarget>();
                if (target != null && target.isActiveAndEnabled)
                {
                    return target.MarkerArea;
                }

                current = current.parent;
            }

            if (eventData == null)
            {
                return string.Empty;
            }

            for (var i = 0; i < specialActionDropTargets.Count; i++)
            {
                var binding = specialActionDropTargets[i];
                if (binding.Rect != null && binding.Rect.gameObject.activeInHierarchy &&
                    RectTransformUtility.RectangleContainsScreenPoint(
                        binding.Rect,
                        eventData.position,
                        eventData.pressEventCamera))
                {
                    return binding.MarkerArea;
                }
            }

            return string.Empty;
        }

        private void SetSpecialActionDropTargetsVisible(string legalArea, bool visible)
        {
            for (var i = 0; i < specialActionDropTargets.Count; i++)
            {
                var binding = specialActionDropTargets[i];
                if (binding.Rect != null) binding.Rect.gameObject.SetActive(visible && binding.MarkerArea == legalArea);
            }
        }

        private void CancelSpecialActionDrag()
        {
            foreach (var image in draggedMarkerImages)
            {
                if (image == null) continue;
                image.enabled = true;
                var countLabel = image.GetComponentInChildren<Text>(true);
                if (countLabel != null) countLabel.enabled = true;
            }
            draggedMarkerImages.Clear();
            FacilityCardDragUtility.DestroyDragGhost(ref specialActionDragGhost);
            draggedSpecialActionMarker = null;
            SetSpecialActionDropTargetsVisible(string.Empty, false);
        }

        private void RenderSelectionState()
        {
            var option = GetCurrentOption();
            var hasStyleCard = option != null;
            SetButtonState(confirmDeclarationButton, !model.DeclareMode || (selectingFacilities && selectionCanConfirm), true);
            view.RenderMode(model, selectedSlotIndexes.Count);

            if (boardOutline != null)
            {
                boardOutline.effectColor = hasStyleCard
                    ? new Color(1f, 0.82f, 0.24f, 1f)
                    : UiTheme.GoldOutlineThin;
                boardOutline.effectDistance = hasStyleCard
                    ? view.CardInteractionLayoutProfile.CityStyleBoardActiveOutlineDistance
                    : view.CardInteractionLayoutProfile.CityStyleBoardInactiveOutlineDistance;
            }

            if (boardTitleText != null)
            {
                boardTitleText.color = hasStyleCard ? UiTheme.GoldText : UiTheme.ValueText;

            }

            for (var i = 0; i < slotBindings.Count; i++)
            {
                var binding = slotBindings[i];
                var selected = selectedSlotIndexes.Contains(binding.SlotIndex);
                binding.Button.interactable = selectingFacilities && binding.Occupied && !binding.Used;
                if (!binding.Occupied)
                {
                    binding.Image.color = EmptySlotColor;
                    binding.Outline.effectColor = EmptySlotColor;
                    binding.Outline.effectDistance = Vector2.zero;
                }
                else if (binding.Used)
                {
                    binding.Image.color = new Color(0.12f, 0.08f, 0.04f, 0.18f);
                    binding.Outline.effectColor = EmptySlotColor;
                    binding.Outline.effectDistance = Vector2.zero;
                }
                else if (selected)
                {
                    binding.Image.color = SelectedSlotBackground;
                    binding.Outline.effectColor = SelectedSlotOutline;
                    binding.Outline.effectDistance =
                        view.CardInteractionLayoutProfile.CityStyleSelectedSlotOutlineDistance;
                }
                else if (hasStyleCard)
                {
                    binding.Image.color = SelectableSlotBackground;
                    binding.Outline.effectColor = new Color(1f, 0.82f, 0.24f, 0.92f);
                    binding.Outline.effectDistance =
                        view.CardInteractionLayoutProfile.CityStyleSelectableSlotOutlineDistance;
                }
                else
                {
                    binding.Image.color = new Color(0.12f, 0.08f, 0.04f, 0.18f);
                    binding.Outline.effectColor = UiTheme.GoldOutlineThin;
                    binding.Outline.effectDistance = view.CardInteractionLayoutProfile.NormalOutlineDistance;
                }
            }

            UpdateMatchStatus(option);
        }

        private void UpdateMatchStatus(CityStyleOptionViewModel option)
        {
            if (matchStatusText == null)
            {
                return;
            }

            if (option == null)
            {
                matchStatusText.text = view.EmptyStatus;
                matchStatusText.color = view.SummaryColor;
                return;
            }

            if (!model.DeclareMode)
            {
                matchStatusText.text = option.CanDeclare ? view.ViewStatus : string.Format(view.UnavailableFormat, option.Reason);
                matchStatusText.color = view.SummaryColor;
                return;
            }

            if (!option.CanDeclare)
            {
                matchStatusText.text = string.Format(view.UnavailableFormat, string.IsNullOrEmpty(option.Reason) ? view.UnmetCondition : option.Reason);
                matchStatusText.color = view.SummaryColor;
                return;
            }

            if (!selectingFacilities)
            {
                matchStatusText.text = view.ViewStatus;
                matchStatusText.color = view.SummaryColor;
                return;
            }

            var countText = string.Format(view.SelectedCountFormat, selectionSelectedFacilityCount, selectionRequiredFacilityCount);
            if (selectionCanConfirm)
            {
                matchStatusText.text = string.Format(view.ValidStatusFormat, selectionRotation) + " · " + countText;
                matchStatusText.color = view.SummaryColor;
            }
            else
            {
                matchStatusText.text = (string.IsNullOrEmpty(selectionReason) ? view.UnmetCondition : selectionReason) + countText;
                matchStatusText.color = view.SummaryColor;
            }
        }

        private void SelectCityStyle(int nextIndex)
        {
            if (!IsShowing || submitting || nextIndex < 0 || nextIndex >= model.Options.Count) return;
            if (nextIndex != currentCityStyleIndex) selectedSlotIndexes.Clear();
            currentCityStyleIndex = nextIndex;
            var option = GetCurrentOption();
            selectingFacilities = model.DeclareMode && option != null && option.CanDeclare;
            ResetValidationState();
            CancelSpecialActionDrag();
            EndLeftPointerGesture();
            RenderCurrentCityStyle();
            if (option != null)
            {
                ValidateCurrentSelection();
            }
        }

        private void HandleBackNavigation()
        {
            if (specialActionPaymentDialog.IsShowing)
            {
                CancelCompositePowerPayment(null);
                return;
            }

            if (specialActionConfirmationObject != null)
            {
                HideSpecialActionWarningConfirmation();
                return;
            }

            if (view != null && view.IsDetail) { view.ShowDetail(false); return; }
            Hide();
        }

        private void ClearCurrentSelection()
        {
            if (IsSpecialActionModalOpen())
            {
                return;
            }

            selectedSlotIndexes.Clear();
            EndLeftPointerGesture();
            ValidateCurrentSelection();
        }

        private void OnBoardLeftPointerDown(Vector2 pointerPosition)
        {
            if (!IsShowing || !selectingFacilities || IsSpecialActionModalOpen())
            {
                return;
            }

            leftPointerHeld = true;
            hasLastPointerPosition = true;
            lastPointerPosition = pointerPosition;
            CaptureBoardGestureGeometry();
        }

        private void OnSlotLeftPointerDown(int slotIndex, Vector2 pointerPosition)
        {
            if (!IsShowing || !selectingFacilities || IsSpecialActionModalOpen())
            {
                return;
            }

            leftPointerHeld = true;
            hasLastPointerPosition = true;
            lastPointerPosition = pointerPosition;
            CaptureBoardGestureGeometry();
        }

        private void OnSlotLeftPointerEnter(int slotIndex, Vector2 pointerPosition)
        {
            if (!IsShowing || !selectingFacilities || !leftPointerHeld)
            {
                return;
            }
            if (!BoardGestureGeometryUnchanged())
            {
                EndLeftPointerGesture();
                return;
            }

            var changed = false;
            if (hasLastPointerPosition)
            {
                changed = AddSlotsAlongPointerSegment(lastPointerPosition, pointerPosition);
            }

            changed |= AddSelectedSlot(slotIndex, false);
            lastPointerPosition = pointerPosition;
            hasLastPointerPosition = true;
            if (changed)
            {
                ValidateCurrentSelection();
            }
        }

        private void OnLeftPointerDrag(Vector2 pointerPosition)
        {
            if (!IsShowing || !selectingFacilities || !leftPointerHeld)
            {
                return;
            }
            if (!BoardGestureGeometryUnchanged())
            {
                EndLeftPointerGesture();
                return;
            }

            var changed = hasLastPointerPosition &&
                          AddSlotsAlongPointerSegment(lastPointerPosition, pointerPosition);
            lastPointerPosition = pointerPosition;
            hasLastPointerPosition = true;
            if (changed)
            {
                ValidateCurrentSelection();
            }
        }

        private void EndLeftPointerGesture()
        {
            leftPointerHeld = false;
            hasLastPointerPosition = false;
        }

        private void CaptureBoardGestureGeometry()
        {
            boardGestureScreenSize = new Vector2Int(Screen.width, Screen.height);
            cityBoardRect?.GetWorldCorners(boardGestureCorners);
        }

        private bool BoardGestureGeometryUnchanged()
        {
            if (cityBoardRect == null || boardGestureScreenSize.x != Screen.width ||
                boardGestureScreenSize.y != Screen.height) return false;
            var corners = new Vector3[4];
            cityBoardRect.GetWorldCorners(corners);
            for (var i = 0; i < corners.Length; i++)
                if ((corners[i] - boardGestureCorners[i]).sqrMagnitude > 0.0001f)
                    return false;
            return true;
        }

        private void OnSlotLeftClick(int slotIndex)
        {
            if (IsShowing && selectingFacilities)
            {
                ToggleSelectedSlot(slotIndex);
            }
        }

        private void ToggleSelectedSlot(int slotIndex)
        {
            var binding = FindSlotBinding(slotIndex);
            if (!IsShowing || submitting || !selectingFacilities || binding == null || !binding.Occupied || binding.Used)
            {
                return;
            }

            if (!selectedSlotIndexes.Remove(slotIndex))
            {
                selectedSlotIndexes.Add(slotIndex);
                selectedSlotIndexes.Sort();
            }

            ValidateCurrentSelection();
        }

        private bool AddSelectedSlot(int slotIndex, bool validate)
        {
            var binding = FindSlotBinding(slotIndex);
            if (!IsShowing || !selectingFacilities || binding == null || !binding.Occupied || binding.Used ||
                selectedSlotIndexes.Contains(slotIndex))
            {
                return false;
            }

            selectedSlotIndexes.Add(slotIndex);
            selectedSlotIndexes.Sort();
            if (validate)
            {
                ValidateCurrentSelection();
            }

            return true;
        }

        private bool AddSlotsAlongPointerSegment(Vector2 start, Vector2 end)
        {
            var changed = false;
            for (var i = 0; i < slotBindings.Count; i++)
            {
                var binding = slotBindings[i];
                if (!binding.Occupied || binding.Used || selectedSlotIndexes.Contains(binding.SlotIndex) ||
                    !SegmentIntersectsRect(start, end, binding.Rect))
                {
                    continue;
                }

                changed |= AddSelectedSlot(binding.SlotIndex, false);
            }

            return changed;
        }

        private void ValidateCurrentSelection()
        {
            ResetValidationState();
            var option = GetCurrentOption();
            if (!IsShowing || !selectingFacilities || option == null || model == null || model.ValidateSelection == null)
            {
                selectionReason = option != null && !option.CanDeclare
                    ? option.Reason ?? string.Empty
                    : view.SelectionUnavailable;
                RenderSelectionState();
                return;
            }

            var selection = new List<int>(selectedSlotIndexes).AsReadOnly();
            var result = model.ValidateSelection(option.CityStyleId, selection);
            if (ReferenceEquals(result, null))
            {
                selectionReason = view.SelectionUnavailable;
                RenderSelectionState();
                return;
            }

            selectionCanConfirm = result.CanConfirm && model.ConfirmSelection != null;
            selectionReason = result.Reason ?? string.Empty;
            selectionRotation = result.RotationDegrees;
            selectionRequiredFacilityCount = result.RequiredFacilityCount;
            selectionSelectedFacilityCount = result.SelectedFacilityCount;
            RenderSelectionState();
        }

        private void ConfirmDeclaration()
        {
            if (!IsShowing || submitting || model == null || !model.DeclareMode) return;
            var revision = model.Revision;
            RefreshProjection(true);
            if (model == null || model.Revision != revision) return;
            ValidateCurrentSelection();
            var option = GetCurrentOption();
            if (!IsShowing || !selectingFacilities || !selectionCanConfirm || option == null ||
                model == null || model.ConfirmSelection == null)
            {
                return;
            }

            var styleId = option.CityStyleId;
            var selection = new List<int>(selectedSlotIndexes).AsReadOnly();
            var activeModel = model;
            var attemptedView = view;
            submitting = true;
            EndLeftPointerGesture();
            if (attemptedView != null)
            {
                attemptedView.gameObject.SetActive(false);
            }

            if (activeModel.ConfirmSelection(styleId, selection))
            {
                if (activeModel.SubmissionStatus?.Invoke() == CityStyleSubmissionStatus.Pending)
                {
                    if (ReferenceEquals(view, attemptedView)) { attemptedView.gameObject.SetActive(true); confirmDeclarationButton.interactable = false; }
                    return;
                }
                if (ReferenceEquals(view, attemptedView))
                {
                    HideInternal(false);
                }

                return;
            }

            if (ReferenceEquals(view, attemptedView) && attemptedView != null)
            {
                submitting = false;
                attemptedView.gameObject.SetActive(true);
                RefreshProjection(true);
                ValidateCurrentSelection();
            }
        }

        private bool IsSpecialActionModalOpen()
        {
            return specialActionPaymentDialog.IsShowing ||
                   specialActionConfirmationObject != null;
        }

        private void ResetValidationState()
        {
            selectionCanConfirm = false;
            selectionReason = string.Empty;
            selectionRequiredFacilityCount = 0;
            selectionSelectedFacilityCount = selectedSlotIndexes.Count;
        }

        private CityStyleOptionViewModel GetCurrentOption()
        {
            if (model == null || model.Options == null || model.Options.Count <= 0 ||
                currentCityStyleIndex < 0 || currentCityStyleIndex >= model.Options.Count)
            {
                return null;
            }

            return model.Options[currentCityStyleIndex];
        }

        private static int ResolveInitialCityStyleIndex(CityStyleOptionsViewModel viewModel)
        {
            if (viewModel.Options == null || viewModel.Options.Count <= 0 ||
                string.IsNullOrEmpty(viewModel.InitialCityStyleId))
            {
                return 0;
            }

            for (var i = 0; i < viewModel.Options.Count; i++)
            {
                var option = viewModel.Options[i];
                if (option != null && option.CityStyleId == viewModel.InitialCityStyleId)
                {
                    return i;
                }
            }

            return 0;
        }

        private CityBoardSlotBinding FindSlotBinding(int slotIndex)
        {
            for (var i = 0; i < slotBindings.Count; i++)
            {
                if (slotBindings[i].SlotIndex == slotIndex)
                {
                    return slotBindings[i];
                }
            }

            return null;
        }

        private void HideInternal(bool invokeCancel, bool preserveInformation = false)
        {
            pageBinding = null;
            var cancel = invokeCancel && model != null ? model.Cancel : null;
            CancelSpecialActionDrag();
            specialActionPaymentDialog.Hide();
            HideSpecialActionWarningConfirmation();
            var oldView = view;
            if (oldView != null)
            {
                if (invokeCancel && model != null)
                    GameplayHudFrame.Active?.CloseInformationPage(oldView.gameObject);
                else if (preserveInformation) GameplayHudFrame.Active?.ReleasePage(oldView.gameObject);
                else GameplayHudFrame.Active?.AbandonInformationPage(oldView.gameObject);
                oldView.ClearCallbacks();
                oldView.DestroyDynamicInstances();
                oldView.gameObject.SetActive(false);
            }

            model = null;
            submitting = false;
            selectingFacilities = false;
            selectedSlotIndexes.Clear();
            slotBindings.Clear();
            cityStyleInfluenceMarkers.Clear();
            specialActionDropTargets.Clear();
            cityStyleInfluenceMarkerRoot = null;
            ResetValidationState();
            EndLeftPointerGesture();

            if (previewCanvasObject != null)
            {
                previewCanvasObject = null;
                overlayObject = null;
                cityBoardRect = null;
            }

            view = null;
            cityStyleCardImage = null;
            cityStyleCardPlaceholder = null;
            cityStyleTitleText = null;
            matchStatusText = null;
            specialActionHintText = null;
            boardTitleText = null;
            confirmDeclarationButton = null;
            boardOutline = null;

            cancel?.Invoke();
        }

        public void Dispose()
        {
            HideInternal(false);
            ReleaseReusableView();
        }

        private void ReleaseReusableView()
        {
            if (reusableView != null)
            {
                reusableView.ClearCallbacks();
                reusableView.gameObject.SetActive(false);
                if (UnityEngine.Application.isPlaying) UnityEngine.Object.Destroy(reusableView.gameObject);
                else UnityEngine.Object.DestroyImmediate(reusableView.gameObject);
            }
            reusableView = reusablePrefab = null;
        }

        private CityBoardSlotViewModel FindCityBoardSlot(int slotIndex)
        {
            var slots = model == null ? null : model.CityBoardSlots;
            if (slots == null)
            {
                return null;
            }

            for (var i = 0; i < slots.Count; i++)
            {
                if (slots[i] != null && slots[i].SlotIndex == slotIndex)
                {
                    return slots[i];
                }
            }

            return null;
        }

        private void SetCityBoardSlotRect(RectTransform rect, int slotIndex)
        {
            view.ApplyCityBoardSlotLayout(rect, slotIndex);
        }

        private static bool SegmentIntersectsRect(Vector2 start, Vector2 end, RectTransform rectTransform)
        {
            if (rectTransform == null)
            {
                return false;
            }

            var canvas = rectTransform.GetComponentInParent<Canvas>();
            var root = canvas == null ? null : canvas.rootCanvas;
            var camera = root == null || root.renderMode == RenderMode.ScreenSpaceOverlay
                ? null : root.worldCamera;
            if (!RectTransformUtility.ScreenPointToLocalPointInRectangle(
                    rectTransform, start, camera, out var localStart) ||
                !RectTransformUtility.ScreenPointToLocalPointInRectangle(
                    rectTransform, end, camera, out var localEnd)) return false;
            var rect = rectTransform.rect;

            var direction = localEnd - localStart;
            var minimumTime = 0f;
            var maximumTime = 1f;
            return ClipSegmentAxis(localStart.x, direction.x, rect.xMin, rect.xMax,
                       ref minimumTime, ref maximumTime) &&
                   ClipSegmentAxis(localStart.y, direction.y, rect.yMin, rect.yMax,
                       ref minimumTime, ref maximumTime);
        }

        private static bool ClipSegmentAxis(
            float start,
            float direction,
            float minimum,
            float maximum,
            ref float minimumTime,
            ref float maximumTime)
        {
            if (Mathf.Abs(direction) <= 0.0001f)
            {
                return start >= minimum && start <= maximum;
            }

            var nearTime = (minimum - start) / direction;
            var farTime = (maximum - start) / direction;
            if (nearTime > farTime)
            {
                var temporary = nearTime;
                nearTime = farTime;
                farTime = temporary;
            }

            minimumTime = Mathf.Max(minimumTime, nearTime);
            maximumTime = Mathf.Min(maximumTime, farTime);
            return minimumTime <= maximumTime;
        }

        private void SetButtonState(Button button, bool interactable, bool emphasizeWhenEnabled)
        {
            if (button != null) button.interactable = interactable;
        }

        private sealed class CityBoardSlotBinding
        {
            public int SlotIndex;
            public RectTransform Rect;
            public Image Image;
            public Outline Outline;
            public Button Button;
            public bool Occupied;
            public bool Used;
        }

        private sealed class SpecialActionDropTargetBinding
        {
            public string MarkerArea;
            public RectTransform Rect;
            public Image Image;
            public Outline Outline;
            public CityStyleSpecialActionDropTarget Target;
        }
    }
}
