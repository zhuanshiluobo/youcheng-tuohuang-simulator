using System;
using NoMadCity.SelectionFX;
using UnityEngine;
using UnityEngine.UI;

namespace YC.Presentation
{
    public sealed class FacilityEffectCardView : MonoBehaviour
    {
        [SerializeField] private RectTransform cardRect;
        [SerializeField] private Image background;
        [SerializeField] private Button button;
        [SerializeField] private Outline outline;
        [SerializeField] private CanvasGroup canvasGroup;
        [SerializeField] private RawImage cardImage;
        [SerializeField] private Text fallbackLabel;
        [SerializeField] private CardPointerInteraction pointerInteraction;
        [SerializeField] private Button detailsButton;
        [SerializeField] private Image selectionImage;
        [SerializeField] private SelectionEffectGraphic selectionEffect;
        [SerializeField] private SelectionEffectInput selectionInput;

        [SerializeField] private RectTransform face;
        [SerializeField] private Vector2 referenceFaceSize = new Vector2(180f, 255f);
        private bool fitCell;
        private float artworkAspect;
        private bool hasSavedSlotFrame;
        private Vector2 savedSlotAnchorMin, savedSlotAnchorMax, savedSlotAnchoredPosition, savedSlotSizeDelta;
        private Quaternion savedSlotLocalRotation;

        public float DefaultAspect => referenceFaceSize.x / Mathf.Max(0.001f, referenceFaceSize.y);
        public float EffectiveArtworkAspect => artworkAspect > 0.01f ? artworkAspect : DefaultAspect;
        public bool HasCustomAspect => artworkAspect > 0.01f && Mathf.Abs(artworkAspect - DefaultAspect) > 0.01f;
        public bool IsLandscapeArtwork => EffectiveArtworkAspect > 1.001f;

        public void SetArtworkAspect(float aspect)
        {
            float normalized = float.IsNaN(aspect) || float.IsInfinity(aspect) || aspect <= 0f ? 0f : aspect;
            if (Mathf.Approximately(artworkAspect, normalized)) return;
            artworkAspect = normalized;
            if (!fitCell) GetComponentInParent<CardPickerRowLayout>()?.Refresh();
        }

        /// <summary>按卡面宽高自适应金属底框：竖版沿用原锚点，横版旋转90度以保四角与边框比例。</summary>
        public void ApplySlotFrame(Vector2 faceSize)
        {
            if (background == null) return;
            var slot = background.rectTransform;
            if (!hasSavedSlotFrame)
            {
                hasSavedSlotFrame = true;
                savedSlotAnchorMin = slot.anchorMin;
                savedSlotAnchorMax = slot.anchorMax;
                savedSlotAnchoredPosition = slot.anchoredPosition;
                savedSlotSizeDelta = slot.sizeDelta;
                savedSlotLocalRotation = slot.localRotation;
            }
            if (faceSize.x > faceSize.y + 0.01f)
            {
                float shortSpan = Mathf.Max(1f, savedSlotAnchorMax.x - savedSlotAnchorMin.x);
                float longSpan = Mathf.Max(1f, savedSlotAnchorMax.y - savedSlotAnchorMin.y);
                slot.anchorMin = new Vector2(0.5f, 0.5f);
                slot.anchorMax = new Vector2(0.5f, 0.5f);
                slot.anchoredPosition = Vector2.zero;
                slot.localRotation = Quaternion.Euler(0f, 0f, 90f);
                slot.sizeDelta = new Vector2(faceSize.y * shortSpan + savedSlotSizeDelta.x, faceSize.x * longSpan + savedSlotSizeDelta.y);
                return;
            }
            slot.anchorMin = savedSlotAnchorMin;
            slot.anchorMax = savedSlotAnchorMax;
            slot.anchoredPosition = savedSlotAnchoredPosition;
            slot.sizeDelta = savedSlotSizeDelta;
            slot.localRotation = savedSlotLocalRotation;
        }

        public void FitIntoCell()
        {
            fitCell = true;
            RefreshCellLayout();
        }

        private void OnRectTransformDimensionsChange()
        {
            if (fitCell) RefreshCellLayout();
        }

        // 供供应区布局在设置矩形之前测量完整底框，避免依赖上一帧尺寸。
        public Vector2 MeasureSlotSize(float availableWidth)
        {
            if (background == null) return Vector2.zero;
            var frame = background.rectTransform;
            var faceSize = FaceSizeForSlotWidth(availableWidth);
            return Vector2.Scale(faceSize, frame.anchorMax - frame.anchorMin) + frame.sizeDelta;
        }

        internal float MeasureArtworkWidth(float slotWidth)
        {
            var artwork = cardImage.rectTransform;
            return FaceSizeForSlotWidth(slotWidth).x * (artwork.anchorMax.x - artwork.anchorMin.x) + artwork.sizeDelta.x;
        }

        private Vector2 FaceSizeForSlotWidth(float availableWidth)
        {
            var frame = background.rectTransform;
            var span = frame.anchorMax - frame.anchorMin;
            var width = Mathf.Max(0f, (availableWidth - frame.sizeDelta.x) / Mathf.Max(.001f, span.x));
            return new Vector2(width, width * referenceFaceSize.y / Mathf.Max(.001f, referenceFaceSize.x));
        }

        private void RefreshCellLayout()
        {
            if (face == null || cardRect == null || background == null) return;
            var column = GetComponent<VerticalLayoutGroup>();
            var input = face.GetComponent<LayoutElement>();
            var slotInput = cardRect.GetComponent<LayoutElement>();
            var supplySlot = cardRect.parent as RectTransform;
            if (column == null || input == null || slotInput == null || supplySlot == null) return;
            // background 引用 Card Face 下向外扩展的 Card Slot 底框。
            // 按底框完整宽度适配供应位，布局占位也包含它，不能只取 Artwork 的尺寸。
            var faceSize = FaceSizeForSlotWidth(supplySlot.rect.width);
            var frameSize = MeasureSlotSize(supplySlot.rect.width);
            slotInput.minWidth = slotInput.preferredWidth = frameSize.x;
            slotInput.minHeight = slotInput.preferredHeight = frameSize.y;
            slotInput.flexibleWidth = slotInput.flexibleHeight = 0f;
            input.minWidth = input.preferredWidth = faceSize.x;
            input.minHeight = input.preferredHeight = faceSize.y;
            input.flexibleWidth = input.flexibleHeight = 0f;
            column.padding = new RectOffset(0, 0, 0, 0);
            if (!CanvasUpdateRegistry.IsRebuildingLayout()) LayoutRebuilder.MarkLayoutForRebuild(cardRect);
        }

        public RectTransform CardRect => cardRect;
        public Image Background => background;
        public Button Button => button;
        public Outline Outline => outline;
        public CanvasGroup CanvasGroup => canvasGroup;
        public RawImage CardImage => cardImage;
        public Text FallbackLabel => fallbackLabel;
        public CardPointerInteraction PointerInteraction => pointerInteraction;
        public Button DetailsButton => detailsButton;
        public Image SelectionImage => selectionImage;
        public SelectionEffectGraphic SelectionEffect => selectionEffect;

        public void SetSelectionEffect(bool show, bool available, bool selected)
        {
            if (selectionEffect == null) return;
            if (selectionImage != null) selectionImage.enabled = false;
            if (selectionInput != null) selectionInput.enabled = show;
            selectionEffect.gameObject.SetActive(show);
            if (show) selectionEffect.SetState(!available ? SelectionEffectGraphic.SelectionState.Unavailable : selected
                ? SelectionEffectGraphic.SelectionState.Selected : SelectionEffectGraphic.SelectionState.Available);
        }

        // 卡槽预制体统一拥有查看手势；页面只提供查看内容与返回上下文。
        public void ConfigureInspection(Action open, Func<bool> isCurrent)
            => ConfigureInspectionCore(open, isCurrent, false);

        public void ConfigureSingleClickInspection(Action open, Func<bool> isCurrent)
            => ConfigureInspectionCore(open, isCurrent, true);

        private void ConfigureInspectionCore(Action open, Func<bool> isCurrent, bool singleClickPreview)
        {
            pointerInteraction.ConfigureDrag(null, null, null, null);
            if (!(button is CardPickerCardButton picker))
                throw new InvalidOperationException("设施效果卡模板必须绑定共用卡牌手势按钮。");
            pointerInteraction.enabled = false;
            if (singleClickPreview) picker.ConfigureSingleClickPreview(open, isCurrent);
            else picker.ConfigurePreview(open, isCurrent);
            if (detailsButton != null) detailsButton.gameObject.SetActive(false);
        }

        public bool TryValidateConfiguration(out string reason)
        {
            if (cardRect == null || background == null || !(button is CardPickerCardButton) || outline == null ||
                canvasGroup == null || cardImage == null || fallbackLabel == null || pointerInteraction == null)
            {
                reason = "设施效果卡模板引用不完整。";
                return false;
            }

            reason = string.Empty;
            return true;
        }
    }
}
