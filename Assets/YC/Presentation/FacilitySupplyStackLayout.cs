using System.Collections.Generic;
using UnityEngine;
using UnityEngine.UI;

namespace YC.Presentation
{
    /// <summary>建设与供应选择共用的设施堆。下层上移125个牌面贴图像素，并计入滚动占位。</summary>
    public sealed class FacilitySupplyStackLayout : LayoutGroup
    {
        private IReadOnlyList<FacilityEffectCardView> cards;
        private float sourcePixelsWidth;
        private float preferredSlotWidth;
        public void Configure(IReadOnlyList<FacilityEffectCardView> topFirst, float artworkWidth, float slotWidth)
        { cards = topFirst; sourcePixelsWidth = artworkWidth; preferredSlotWidth = slotWidth; SetDirty(); }
        private float LayerStepAtWidth(float width)
        {
            if (cards == null || cards.Count < 2 || sourcePixelsWidth <= 0f || cards[0].CardImage.texture == null) return 0f;
            return 125f * cards[0].MeasureArtworkWidth(width) / sourcePixelsWidth;
        }
        public float LayerStep => LayerStepAtWidth(rectTransform.rect.width);
        internal float MeasureHeight(float width)
        {
            if (cards == null || cards.Count == 0) return 0f;
            return cards[0].MeasureSlotSize(width).y + (cards.Count - 1) * LayerStepAtWidth(width);
        }
        private float CardHeight => cards == null || cards.Count == 0 ? 0f : cards[0].MeasureSlotSize(rectTransform.rect.width).y;
        public override void CalculateLayoutInputHorizontal()
        { base.CalculateLayoutInputHorizontal(); SetLayoutInputForAxis(0f, preferredSlotWidth, 1f, 0); }
        public override void CalculateLayoutInputVertical()
        {
            var height = MeasureHeight(rectTransform.rect.width);
            SetLayoutInputForAxis(height, height, 0f, 1);
        }
        public override void SetLayoutHorizontal()
        {
            if (cards == null) return;
            foreach (var card in cards) SetChildAlongAxis(card.CardRect, 0, 0f, rectTransform.rect.width);
        }
        public override void SetLayoutVertical()
        {
            if (cards == null) return;
            var step = LayerStep; var height = CardHeight;
            for (int n = 0; n < cards.Count; n++)
                SetChildAlongAxis(cards[n].CardRect, 1, (cards.Count - 1 - n) * step, height);
        }
    }
}
