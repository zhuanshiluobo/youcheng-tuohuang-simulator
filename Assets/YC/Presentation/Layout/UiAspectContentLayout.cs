using UnityEngine;
using UnityEngine.UI;

namespace YC.Presentation
{
    /// <summary>比例图像的唯一尺寸驱动者；坐标映射继续使用被驱动的最终图像矩形。</summary>
    public sealed class UiAspectContentLayout : LayoutGroup
    {
        [SerializeField] private RectTransform artwork;
        [SerializeField] private Vector2 preferredSize = new Vector2(270f, 500f);
        [SerializeField] private UiCitySlotsLayout projectedSlots;
        [SerializeField, Min(0f)] private float minimumSideInset;
        private bool fitAvailableSpace;
        private bool standaloneColumn;

        public float ArtworkAspect => preferredSize.x / Mathf.Max(1f, preferredSize.y);
        private float Left => Mathf.Max(padding.left, minimumSideInset);
        private float Right => Mathf.Max(padding.right, minimumSideInset);
        public float HorizontalInsets => Left + Right;
        public float VerticalInsets => padding.vertical;
        public float WidthForHeight(float height) =>
            HorizontalInsets + Mathf.Max(0f, height - VerticalInsets) * ArtworkAspect;

        public void SetStandaloneColumn(bool standalone)
        {
            if (standaloneColumn == standalone) return;
            standaloneColumn = standalone;
            SetDirty();
        }

        public void SetFitAvailableSpace(bool fit)
        {
            if (fitAvailableSpace == fit) return;
            fitAvailableSpace = fit;
            SetDirty();
        }

        public override void CalculateLayoutInputHorizontal() { base.CalculateLayoutInputHorizontal(); }
        public override void CalculateLayoutInputVertical() { }
        public override void SetLayoutHorizontal() { Arrange(); }
        public override void SetLayoutVertical() { Arrange(); }
        private void Arrange()
        {
            if (artwork == null) return;
            var available = new Vector2(Mathf.Max(0f, rectTransform.rect.width - HorizontalInsets),
                Mathf.Max(0f, rectTransform.rect.height - VerticalInsets));
            var scale = Mathf.Min(available.x / Mathf.Max(1f, preferredSize.x), available.y / Mathf.Max(1f, preferredSize.y));
            bool fit = fitAvailableSpace || standaloneColumn;
            if (!fit) scale = Mathf.Min(1f, scale);
            var size = preferredSize * scale;
            SetChildAlongAxis(artwork, 0, Left + (available.x - size.x) * GetAlignmentOnAxis(0), size.x);
            SetChildAlongAxis(artwork, 1, padding.top + (fit ? (available.y - size.y) * GetAlignmentOnAxis(1) : 0f), size.y);
            if (projectedSlots != null) projectedSlots.Refresh();
        }
    }
}
