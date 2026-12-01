using UnityEngine;
using UnityEngine.UI;

namespace YC.Presentation
{
    public sealed class UiHudTopBarLayout : HorizontalLayoutGroup
    {
        [SerializeField] private RectTransform controls;

        public override void CalculateLayoutInputHorizontal()
        {
            base.CalculateLayoutInputHorizontal();
            if (controls == null || rectTransform.rect.width <= 0f) return;
            float available = rectTransform.rect.width - padding.horizontal - spacing * (rectChildren.Count - 1);
            float statusWidth = 0f;
            foreach (var child in rectChildren)
            {
                if (child == controls) available -= LayoutUtility.GetMinWidth(child);
                else statusWidth += LayoutUtility.GetMinWidth(child);
            }
            float scale = statusWidth > 0f ? Mathf.Clamp01(available / statusWidth) : 1f;
            bool changed = false;
            foreach (var child in rectChildren)
            {
                if (child == controls || Mathf.Approximately(child.localScale.x, scale)) continue;
                child.localScale = Vector3.one * scale;
                changed = true;
            }
            if (changed) base.CalculateLayoutInputHorizontal();
        }
    }
}
