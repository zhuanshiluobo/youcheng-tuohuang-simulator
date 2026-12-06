using UnityEngine;
using UnityEngine.UI;

namespace YC.Presentation
{
    public sealed class ActionLogRowView : MonoBehaviour
    {
        [SerializeField] private Image background;
        [SerializeField] private LayoutElement layout;
        [SerializeField] private Text label;

        public bool TryValidateConfiguration(out string reason)
        {
            if (background == null || layout == null || label == null)
            {
                reason = "行动日志行模板引用不完整。";
                return false;
            }

            reason = string.Empty;
            return true;
        }

        private float minimumHeight;
        private bool hasMeasuredRow;

        public void Bind(string value, Color accent, float height)
        {
            minimumHeight = height;
            hasMeasuredRow = GetComponent<UiMeasuredTextRow>() != null;
            background.color = new Color(accent.r, accent.g, accent.b, 0.18f);
            layout.minHeight = height;
            label.text = value ?? string.Empty;
            if (!hasMeasuredRow)
            {
                UpdateFallbackPreferredHeight();
            }
        }

        private void OnRectTransformDimensionsChange()
        {
            if (!hasMeasuredRow && layout != null && label != null && !string.IsNullOrEmpty(label.text))
            {
                UpdateFallbackPreferredHeight();
            }
        }

        private void UpdateFallbackPreferredHeight()
        {
            float width = label.rectTransform.rect.width;
            if (width <= 1f && transform is RectTransform selfRect) width = Mathf.Max(200f, selfRect.rect.width - 32f);
            var settings = label.GetGenerationSettings(new Vector2(Mathf.Max(1f, width), 0f));
            settings.resizeTextForBestFit = false;
            settings.horizontalOverflow = HorizontalWrapMode.Wrap;
            settings.verticalOverflow = VerticalWrapMode.Overflow;
            float ppu = label.pixelsPerUnit > 0f ? label.pixelsPerUnit : 1f;
            float preferred = label.cachedTextGeneratorForLayout.GetPreferredHeight(label.text, settings) / ppu;
            layout.preferredHeight = Mathf.Max(minimumHeight, Mathf.Ceil(preferred + 16f));
        }
    }
}
