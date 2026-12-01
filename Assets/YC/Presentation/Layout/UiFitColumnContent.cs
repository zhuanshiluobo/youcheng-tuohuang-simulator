using UnityEngine;
using UnityEngine.UI;

namespace YC.Presentation
{
    /// <summary>按列宽和当前可见模块的最小总高度，统一缩放侧栏及其输入区域。</summary>
    public sealed class UiFitColumnContent : LayoutGroup
    {
        [SerializeField] private RectTransform content;
        [SerializeField, Min(1f)] private float designWidth = 552f;
        public float DesignWidth => designWidth;
        public override void CalculateLayoutInputVertical() { }
        public override void SetLayoutHorizontal() => Fit();
        public override void SetLayoutVertical() => Fit();

        private void Fit()
        {
            if (content == null) return;
            var available = rectTransform.rect.size;
            if (available.x <= 0f || available.y <= 0f) return;
            float scale = available.x / designWidth;
            float minimumHeight = LayoutUtility.GetMinHeight(content);
            if (minimumHeight > 0f) scale = Mathf.Min(scale, available.y / minimumHeight);
            if (!Mathf.Approximately(content.localScale.x, scale)) content.localScale = Vector3.one * scale;
            float left = (available.x - designWidth * scale) * .5f;
            SetChildAlongAxisWithScale(content, 0, left, designWidth, scale);
            SetChildAlongAxisWithScale(content, 1, 0f, available.y / scale, scale);
        }
    }
}
