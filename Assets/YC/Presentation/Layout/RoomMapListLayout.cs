using UnityEngine;
using UnityEngine.UI;

namespace YC.Presentation
{
    /// <summary>地图按钮保留预制体的图、标签和选中层比例，列表高度包含完整点击区域。</summary>
    public sealed class RoomMapListLayout : LayoutGroup
    {
        [SerializeField] private float spacing;
        [SerializeField] private RectTransform viewport;
        private float fittedHeight;
        private float ScaleFor(RectTransform tile) => Mathf.Max(.01f, Mathf.Min(
            (rectTransform.rect.width - padding.horizontal) / Mathf.Max(1f, tile.rect.width),
            (viewport.rect.height - padding.vertical) / Mathf.Max(1f, tile.rect.height)));

        private void LateUpdate()
        {
            // Content 顶部锚定，视口只改变高度时也需要重新测量地图缩放和滚动范围。
            if (!Mathf.Approximately(fittedHeight, viewport.rect.height)) SetDirty();
        }

        public override void CalculateLayoutInputHorizontal()
        {
            base.CalculateLayoutInputHorizontal();
            SetLayoutInputForAxis(0f, 0f, 1f, 0);
        }

        public override void SetLayoutHorizontal()
        {
            fittedHeight = viewport.rect.height;
            foreach (var tile in rectChildren)
            {
                var scale = ScaleFor(tile);
                m_Tracker.Add(this, tile, DrivenTransformProperties.Scale);
                tile.localScale = new Vector3(scale, scale, 1f);
                var x = padding.left + (rectTransform.rect.width - padding.horizontal - tile.rect.width * scale) * .5f;
                SetChildAlongAxisWithScale(tile, 0, x, scale);
            }
        }

        public override void CalculateLayoutInputVertical()
        {
            var height = padding.vertical + Mathf.Max(0, rectChildren.Count - 1) * spacing;
            foreach (var tile in rectChildren) height += tile.rect.height * ScaleFor(tile);
            SetLayoutInputForAxis(height, height, 0f, 1);
        }

        public override void SetLayoutVertical()
        {
            float y = padding.top;
            foreach (var tile in rectChildren)
            {
                var scale = ScaleFor(tile);
                SetChildAlongAxisWithScale(tile, 1, y, scale);
                y += tile.rect.height * scale + spacing;
            }
        }
    }
}
