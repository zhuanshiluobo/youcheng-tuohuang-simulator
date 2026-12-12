using UnityEngine;
using UnityEngine.UI;

namespace YC.Presentation
{
    /// <summary>横向只在内容最小可读宽度超过 viewport 时增宽，由 ScrollRect 提供访问。</summary>
    public sealed class UiScrollContentWidth : MonoBehaviour, ILayoutSelfController
    {
        [SerializeField] private RectTransform viewport;
        private ScrollRect cachedScroll;
        private bool scrollResolved;
        private bool defaultHorizontal;

        public void SetLayoutHorizontal()
        {
            var rect = transform as RectTransform;
            if (rect == null || viewport == null) return;
            float viewportWidth = viewport.rect.width;
            float minWidth = LayoutUtility.GetMinWidth(rect);
            rect.SetSizeWithCurrentAnchors(RectTransform.Axis.Horizontal, Mathf.Max(viewportWidth, minWidth));
            if (!scrollResolved)
            {
                cachedScroll = viewport.GetComponentInParent<ScrollRect>();
                if (cachedScroll != null && cachedScroll.content == rect)
                    defaultHorizontal = cachedScroll.horizontal;
                else
                    cachedScroll = null;
                scrollResolved = true;
            }
            if (cachedScroll != null)
            {
                bool shouldScroll = defaultHorizontal || (viewportWidth > 0f && minWidth > viewportWidth + 0.5f);
                if (cachedScroll.horizontal != shouldScroll)
                {
                    cachedScroll.horizontal = shouldScroll;
                    if (!shouldScroll)
                    {
                        cachedScroll.StopMovement();
                        cachedScroll.horizontalNormalizedPosition = 0f;
                    }
                }
            }
        }
        public void SetLayoutVertical() { }
#if UNITY_EDITOR
        public void ConfigureForEditor(RectTransform value) { viewport = value; }
#endif
    }
}
